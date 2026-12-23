namespace Orbis.Stream.Core.Streaming;

/// <summary>
/// FFmpeg scopes decoder threads to one input and encoder threads to one output.
/// Its filter graphs have separate pools. Size each at startup so extra inputs and
/// parallel broadcasts do not each create a full machine's worth of workers.
/// </summary>
internal readonly record struct FfmpegThreads(int Decoder, int Filters, int Encoder)
{
    internal static FfmpegThreads For(int processors, int broadcasts, int videoInputs, MediaOutput output)
    {
        var cores = Math.Max(1, processors);
        var share = 1 + (cores - 1) / Math.Max(1, broadcasts);
        var inputs = Math.Max(1, videoInputs);
        var heavy = (long)output.Width * output.Height > 1920 * 1080 || output.FrameRate > 30;

        // Frame threading holds decoded pictures in memory. Divide that work between
        // moving sources, leaving a still image out of the division.
        var decoder = Math.Clamp(share / inputs / 2, Math.Min(cores, 2), heavy ? 6 : 4);
        var filters = Math.Clamp(share / 3, 1, heavy ? 6 : 4);
        // Keep enough parallelism for x264 to finish a frame on time even when
        // several encoders compete. The counts are worker limits, not CPU affinity.
        var encoder = Math.Min(cores, Math.Clamp(share, 4, heavy ? 16 : 8));
        return new FfmpegThreads(decoder, filters, encoder);
    }
}
