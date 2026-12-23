using Orbis.Stream.Core.Streaming;

namespace Orbis.Stream.Tests;

public sealed class SharedFlvTests
{
    [Fact]
    public async Task ReadersStartFromByteZeroAndKeepIndependentPositionsAcrossPages()
    {
        var bytes = new byte[SharedFlv.PageSize * 16 + 181];
        new Random(9).NextBytes(bytes);
        using var source = new MemoryStream(bytes);
        var shared = new SharedFlv(source);
        var first = shared.Subscribe()!;
        var copy = new byte[bytes.Length];
        first.ReadExactly(copy.AsSpan(0, 90017));
        var second = shared.Subscribe()!;
        using var other = new MemoryStream();
        await Task.WhenAll(Task.Run(() => first.ReadExactly(copy.AsSpan(90017))),
            Task.Run(() => second.CopyTo(other))).WaitAsync(TimeSpan.FromSeconds(5));
        Assert.True(bytes.AsSpan().SequenceEqual(copy));
        Assert.True(bytes.AsSpan().SequenceEqual(other.ToArray()));
        Assert.True(second.AtEnd);
        Assert.Null(shared.Subscribe());
        Assert.False(shared.Remove(first));
        Assert.True(shared.Remove(second));
    }

    [Fact]
    public void StalledChannelCannotBlockOtherReadersOrGrowTheBufferIndefinitely()
    {
        var bytes = new byte[SharedFlv.PageSize * 8 + 1];
        new Random(20).NextBytes(bytes);
        using var source = new MemoryStream(bytes);
        var shared = new SharedFlv(source, maxPages: 4);
        var slow = shared.Subscribe()!;
        var fast = shared.Subscribe()!;
        using var output = new MemoryStream();
        fast.CopyTo(output);
        Assert.True(bytes.AsSpan().SequenceEqual(output.ToArray()));
        Assert.True(slow.Overrun);
        Assert.Throws<IOException>(() => slow.ReadByte());
        Assert.False(shared.Remove(slow));
        Assert.True(shared.Remove(fast));
    }

    [Fact]
    public void LateStartRequiresAnIndependentEncoder()
    {
        using var source = new MemoryStream(new byte[5]);
        var shared = new SharedFlv(source, joinMilliseconds: 0);
        var first = shared.Subscribe()!;
        Assert.Equal(0, first.ReadByte());
        Assert.Null(shared.Subscribe());
        Assert.True(shared.Remove(first));
    }
}
