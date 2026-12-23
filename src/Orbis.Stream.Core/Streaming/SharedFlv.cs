using System.Buffers;
using System.Diagnostics;

namespace Orbis.Stream.Core.Streaming;

/// <summary>
/// Each relay pulls from its own position in the same FLV. Only the leading relay reads
/// the pipe, preserving FFmpeg backpressure even with one destination. Keep the beginning
/// briefly for other starts, then only the distance between the fastest and slowest readers.
/// </summary>
internal sealed class SharedFlv(System.IO.Stream source, int maxPages = 512, int joinMilliseconds = 15_000)
{
    internal const int PageSize = 64 * 1024;
    private readonly object _gate = new();
    private readonly List<Reader> _readers = [];
    private readonly Dictionary<long, byte[]> _pages = [];
    private readonly long _started = Stopwatch.GetTimestamp();
    private long _firstPage;
    private long _written;
    private bool _reading;
    private bool _eof;
    private Exception? _error;

    internal Reader? Subscribe()
    {
        lock (_gate)
        {
            if (_firstPage != 0 || _eof || (_readers.Count > 0 && !Joining)) return null;
            var reader = new Reader(this);
            _readers.Add(reader);
            return reader;
        }
    }

    // Reserve half the window for differences in preroll, pacing and connection speed.
    private bool Joining => _written < (long)maxPages * PageSize / 2
        && Stopwatch.GetElapsedTime(_started).TotalMilliseconds < joinMilliseconds;

    internal bool Remove(Reader reader)
    {
        lock (_gate)
        {
            _readers.Remove(reader);
            reader.Closed = true;
            Trim();
            Monitor.PulseAll(_gate);
            return _readers.Count == 0;
        }
    }

    private void Trim()
    {
        var keep = _written / PageSize;
        if (_readers.Count == 0)
        {
            if (!_reading) keep++;
        }
        else
        {
            if (Joining) return;
            foreach (var reader in _readers)
                if (!reader.Overrun) keep = Math.Min(keep, reader.Cursor / PageSize);
        }
        while (_firstPage < keep && _pages.Remove(_firstPage, out var old))
        {
            ArrayPool<byte>.Shared.Return(old);
            _firstPage++;
        }
    }

    private int Read(Reader reader, Span<byte> destination)
    {
        while (!destination.IsEmpty)
        {
            byte[] page;
            int offset;
            lock (_gate)
            {
                if (reader.Closed) return 0;
                if (reader.Overrun) throw new IOException("Destination fell behind the shared FLV buffer.");
                if (reader.Cursor < _written)
                {
                    offset = (int)(reader.Cursor % PageSize);
                    var count = (int)Math.Min(_written - reader.Cursor, Math.Min(destination.Length, PageSize - offset));
                    _pages[reader.Cursor / PageSize].AsSpan(offset, count).CopyTo(destination);
                    reader.Cursor += count;
                    return count;
                }
                if (_error is not null) throw new IOException("Reading the shared encoder failed.", _error);
                if (_eof) return 0;
                if (_reading)
                {
                    Monitor.Wait(_gate);
                    continue;
                }

                var index = _written / PageSize;
                offset = (int)(_written % PageSize);
                if (offset == 0)
                {
                    if (index - _firstPage >= maxPages)
                    {
                        // Fail only the lagging publish, which can reconnect at its own position.
                        foreach (var other in _readers)
                            if (other.Cursor / PageSize <= _firstPage) other.Overrun = true;
                    }
                    Trim();
                    _pages[index] = ArrayPool<byte>.Shared.Rent(PageSize);
                }
                page = _pages[index];
                _reading = true;
            }

            // Never hold the lock over a blocking pipe read. Other relays can drain
            // earlier bytes and a stop can still release the last reader and kill FFmpeg.
            var bytes = 0;
            Exception? error = null;
            try
            {
                bytes = source.Read(page, offset, PageSize - offset);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                error = ex;
            }
            finally
            {
                lock (_gate)
                {
                    _error = error;
                    _eof = bytes == 0;
                    _written += bytes;
                    _reading = false;
                    if (_readers.Count == 0) Trim();
                    Monitor.PulseAll(_gate);
                }
            }
        }
        return 0;
    }

    internal sealed class Reader(SharedFlv owner) : System.IO.Stream
    {
        internal long Cursor;
        internal bool Closed;
        internal volatile bool Overrun;
        internal bool AtEnd
        {
            get
            {
                lock (owner._gate) return owner._eof && owner._error is null && Cursor == owner._written;
            }
        }

        public override int Read(Span<byte> buffer) => owner.Read(this, buffer);
        public override int Read(byte[] buffer, int offset, int count) => Read(buffer.AsSpan(offset, count));
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position { get => Cursor; set => throw new NotSupportedException(); }
        public override void Flush() { }
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}
