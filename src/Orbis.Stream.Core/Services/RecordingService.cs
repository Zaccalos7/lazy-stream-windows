using System.Diagnostics;
using System.Globalization;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.Logging;
using Orbis.Stream.Core.Configuration;
using Orbis.Stream.Core.Contracts;
using Orbis.Stream.Core.Domain;
using Orbis.Stream.Core.Http;
using Orbis.Stream.Core.I18n;
using Orbis.Stream.Core.Streaming;

namespace Orbis.Stream.Core.Services;

/// <summary>
/// Manages local MP4 recording of a composed scene through FFmpeg without any streaming channel or
/// profile. At most one recording runs at a time; stopping sends <c>q</c> on FFmpeg's stdin so the
/// MP4 container closes cleanly.
/// </summary>
public sealed class RecordingService : IAsyncDisposable
{
    private const double DefaultFrameRate = 30d;
    private const string DefaultFilePrefix = "Orbis-Recording";
    private static readonly TimeSpan StopGraceTimeout = TimeSpan.FromSeconds(10);

    private readonly FfmpegToolLocator _locator;
    private readonly FfmpegProbe _probe;
    private readonly OverlayLibrary _overlays;
    private readonly MediaProxyService _proxies;
    private readonly EncoderTuningService _tuning;
    private readonly OrbisRuntimeOptions _options;
    private readonly Localizer _localizer;
    private readonly ResponseFactory _responses;
    private readonly ILogger<RecordingService> _logger;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private readonly Lock _stateLock = new();

    private ActiveRecording? _active;
    private string? _lastSavedPath;
    private string? _lastError;
    private int _disposed;

    public RecordingService(
        FfmpegToolLocator locator,
        FfmpegProbe probe,
        OverlayLibrary overlays,
        MediaProxyService proxies,
        EncoderTuningService tuning,
        OrbisRuntimeOptions options,
        Localizer localizer,
        ResponseFactory responses,
        ILogger<RecordingService> logger)
    {
        _locator = locator;
        _probe = probe;
        _overlays = overlays;
        _proxies = proxies;
        _tuning = tuning;
        _options = options;
        _localizer = localizer;
        _responses = responses;
        _logger = logger;
    }

    public bool IsRecording
    {
        get
        {
            lock (_stateLock)
            {
                return _active is not null;
            }
        }
    }

    /// <summary>
    /// Windows default Videos library folder, falling back to <c>~/Videos</c> or a folder under
    /// the application's data directory in headless/service environments.
    /// </summary>
    public string DefaultOutputDirectory()
    {
        var myVideos = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        if (!string.IsNullOrWhiteSpace(myVideos))
        {
            return myVideos;
        }

        var userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(userProfile))
        {
            return Path.Combine(userProfile, "Videos");
        }

        return Path.Combine(_options.DataDirectory, "recordings");
    }

    public RecordingSnapshot Snapshot()
    {
        var defaultFolder = DefaultOutputDirectory();
        ActiveRecording? active;
        string? lastSavedPath;
        string? lastError;

        lock (_stateLock)
        {
            active = _active;
            lastSavedPath = _lastSavedPath;
            lastError = _lastError;
        }

        if (active is null)
        {
            return new RecordingSnapshot(
                IsRecording: false,
                OutputPath: null,
                OutputFolder: null,
                DefaultOutputFolder: defaultFolder,
                Name: null,
                Width: 0,
                Height: 0,
                FrameRate: 0,
                ElapsedMilliseconds: 0,
                FileSizeBytes: 0,
                LastSavedPath: lastSavedPath,
                LastError: lastError);
        }

        var wallElapsedMs = Math.Max(0L, Environment.TickCount64 - active.StartedTicks);
        var reportedProgressMs = Interlocked.Read(ref active.ProgressMilliseconds);
        var elapsedMs = Math.Max(reportedProgressMs, wallElapsedMs);
        var reportedBytes = Interlocked.Read(ref active.ReportedBytes);
        var fileBytes = TryReadFileSize(active.OutputPath) ?? reportedBytes;

        return new RecordingSnapshot(
            IsRecording: true,
            OutputPath: active.OutputPath,
            OutputFolder: active.OutputFolder,
            DefaultOutputFolder: defaultFolder,
            Name: active.Name,
            Width: active.Width,
            Height: active.Height,
            FrameRate: active.FrameRate,
            ElapsedMilliseconds: elapsedMs,
            FileSizeBytes: fileBytes,
            LastSavedPath: null,
            LastError: null);
    }

    public async Task<(MessageResponse Response, RecordingSnapshot Snapshot)> StartAsync(
        StartRecordingRequest request,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            lock (_stateLock)
            {
                if (_active is not null)
                {
                    throw new LiveException("recording.already.running");
                }
            }

            ValidateRequest(request);

            var canvasWidth = FfmpegCommandBuilder.Even(request.Width);
            var canvasHeight = FfmpegCommandBuilder.Even(request.Height);
            if (canvasWidth <= 0 || canvasHeight <= 0)
            {
                throw new NotFoundCustomException("scene.size.required");
            }

            var outputFolder = ResolveAndVerifyOutputFolder(request.OutputFolder);
            var outputPath = ResolveOutputPath(outputFolder, request.FileName, request.Name);
            var frameRate = request.FrameRate is >= 1d and <= 120d ? request.FrameRate.Value : DefaultFrameRate;
            var recordingName = string.IsNullOrWhiteSpace(request.Name) ? DefaultFilePrefix : request.Name.Trim();

            var rawItems = request.Items!;
            var fileProbes = await ProbeFilesAsync(rawItems, cancellationToken).ConfigureAwait(false);
            var compositionItems = await BuildCompositionItemsAsync(rawItems, fileProbes, cancellationToken)
                .ConfigureAwait(false);

            var onlyFiles = compositionItems.All(item => !item.Kind.IsCaptureDevice());
            var duration = onlyFiles ? LongestFileDuration(compositionItems, fileProbes) : null;

            var webpInputs = WebpOverlayInputs.Prepare(compositionItems);
            Process? process = null;
            try
            {
                var videoEncoder = await ResolveVideoEncoderAsync(cancellationToken).ConfigureAwait(false);
                var arguments = FfmpegCommandBuilder.BuildRecording(new FfmpegRecordingRequest(
                    webpInputs.Items,
                    outputPath,
                    canvasWidth,
                    canvasHeight,
                    frameRate,
                    videoEncoder,
                    duration));

                var startInfo = _locator.CreateStartInfo(_locator.FfmpegPath, arguments);
                startInfo.RedirectStandardInput = true;

                process = new Process { StartInfo = startInfo, EnableRaisingEvents = true };
                if (!process.Start())
                {
                    throw new InvalidOperationException($"Unable to start ffmpeg for recording {outputPath}");
                }

                var session = new ActiveRecording(
                    process,
                    webpInputs,
                    outputPath,
                    outputFolder,
                    recordingName,
                    canvasWidth,
                    canvasHeight,
                    frameRate);

                lock (_stateLock)
                {
                    _lastSavedPath = null;
                    _lastError = null;
                    _active = session;
                }

                session.MonitorTask = MonitorSessionAsync(session);
                _logger.LogInformation("Local recording started -> {OutputPath} ({Width}x{Height} @ {FrameRate} fps)",
                    outputPath, canvasWidth, canvasHeight, frameRate);

                return (_responses.Build("recording.started", StatusCodes.Status201Created), Snapshot());
            }
            catch
            {
                if (process is not null)
                {
                    KillQuietly(process);
                    process.Dispose();
                }

                webpInputs.Dispose();
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task<(MessageResponse Response, RecordingSnapshot Snapshot)> StopAsync()
    {
        await _gate.WaitAsync().ConfigureAwait(false);
        try
        {
            ActiveRecording? session;
            lock (_stateLock)
            {
                session = _active;
            }

            if (session is null)
            {
                return (_responses.Build("recording.not.running", StatusCodes.Status200OK), Snapshot());
            }

            session.StopRequested = true;
            _logger.LogInformation("Stopping local recording {OutputPath}", session.OutputPath);

            try
            {
                await session.Process.StandardInput.WriteAsync("q\n").ConfigureAwait(false);
                await session.Process.StandardInput.FlushAsync().ConfigureAwait(false);
                session.Process.StandardInput.Close();
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
            {
                // Process has already exited or closed stdin.
            }

            using var grace = new CancellationTokenSource(StopGraceTimeout);
            try
            {
                await session.Process.WaitForExitAsync(grace.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                _logger.LogWarning("Recording ffmpeg did not exit gracefully in time; terminating process");
                KillQuietly(session.Process);
                await session.Process.WaitForExitAsync().ConfigureAwait(false);
            }

            if (session.MonitorTask is not null)
            {
                await session.MonitorTask.ConfigureAwait(false);
            }

            return (_responses.Build("recording.stopped", StatusCodes.Status200OK, [session.OutputPath]), Snapshot());
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1)
        {
            return;
        }

        await StopAsync().ConfigureAwait(false);
        _gate.Dispose();
    }

    private void ValidateRequest(StartRecordingRequest request)
    {
        if (request.Width <= 0 || request.Height <= 0)
        {
            throw new NotFoundCustomException("scene.size.required");
        }

        var items = request.Items ?? [];
        if (items.Count == 0)
        {
            throw new NotFoundCustomException("scene.empty");
        }

        var sceneName = string.IsNullOrWhiteSpace(request.Name) ? DefaultFilePrefix : request.Name.Trim();
        if (!items.Any(item => item.SourceKind.HasPicture()))
        {
            throw new NotFoundCustomException("scene.no.picture", [sceneName]);
        }

        var sources = items.Where(item => !item.SourceKind.IsOverlay()).ToList();
        var seen = new HashSet<(SourceKind, string)>(
            sources.Select(item => (item.SourceKind, item.SourceTarget ?? string.Empty)));
        if (sources.Count != seen.Count)
        {
            throw new NotFoundCustomException("scene.duplicated.kind");
        }

        var microphones = items
            .Select(item => item.SourceKind switch
            {
                SourceKind.Microphone => item.SourceTarget,
                SourceKind.Camera when item.SourceTarget is not null
                    && item.SourceTarget.IndexOf(":audio=", StringComparison.Ordinal) is var at and >= 0
                    => item.SourceTarget[(at + 1)..],
                _ => null
            })
            .OfType<string>()
            .ToList();
        if (microphones.Count != microphones.Distinct(StringComparer.Ordinal).Count())
        {
            throw new NotFoundCustomException("scene.duplicated.kind");
        }

        foreach (var item in items)
        {
            if (!item.SourceKind.IsDefined() || string.IsNullOrWhiteSpace(item.SourceTarget))
            {
                throw new NotFoundCustomException("scene.item.no.target");
            }

            var label = item.Label ?? item.SourceTarget;
            if (item.SourceKind == SourceKind.File
                && !File.Exists(StreamingService.NormalizeUserPath(item.SourceTarget)))
            {
                throw new NotFoundCustomException("scene.item.file.missing", [item.SourceTarget]);
            }

            if (item.SourceKind.IsOverlay() && !_overlays.Contains(item.SourceTarget))
            {
                throw new NotFoundCustomException("scene.overlay.unknown", [label]);
            }

            if (item.SourceKind.HasPicture() && (item.Width <= 0 || item.Height <= 0))
            {
                throw new NotFoundCustomException("scene.item.no.size", [label]);
            }

            if (item.SourceKind.HasPicture()
                && (item.X < 0 || item.Y < 0
                    || item.X + item.Width > request.Width || item.Y + item.Height > request.Height))
            {
                throw new NotFoundCustomException("scene.item.out.of.canvas", [label]);
            }
        }
    }

    internal string ResolveAndVerifyOutputFolder(string? requestedFolder)
    {
        var raw = string.IsNullOrWhiteSpace(requestedFolder)
            ? DefaultOutputDirectory()
            : StreamingService.NormalizeUserPath(requestedFolder);

        if (string.IsNullOrWhiteSpace(raw) || !Path.IsPathRooted(raw) || File.Exists(raw))
        {
            throw new NotFoundCustomException("recording.folder.invalid", [raw]);
        }

        try
        {
            var fullFolder = Path.GetFullPath(raw);
            if (File.Exists(fullFolder))
            {
                throw new NotFoundCustomException("recording.folder.invalid", [raw]);
            }

            Directory.CreateDirectory(fullFolder);
            var probe = Path.Combine(fullFolder, $".orbis-write-probe-{Guid.NewGuid():N}");
            try
            {
                File.WriteAllText(probe, string.Empty);
            }
            finally
            {
                if (File.Exists(probe))
                {
                    File.Delete(probe);
                }
            }

            return fullFolder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException
            or NotSupportedException or System.Security.SecurityException)
        {
            _logger.LogWarning(ex, "Recording folder is not writable: {Folder}", raw);
            throw new NotFoundCustomException("recording.folder.invalid", [raw]);
        }
    }

    internal static string ResolveOutputPath(string folder, string? fileName, string? sceneName)
    {
        var hasCustomName = !string.IsNullOrWhiteSpace(fileName);
        var rawBase = hasCustomName
            ? fileName!.Trim()
            : !string.IsNullOrWhiteSpace(sceneName)
                ? sceneName!.Trim()
                : DefaultFilePrefix;

        if (rawBase.EndsWith(".mp4", StringComparison.OrdinalIgnoreCase))
        {
            rawBase = rawBase[..^4];
        }

        var invalid = Path.GetInvalidFileNameChars();
        var cleaned = new string(rawBase
            .Select(ch => ch is '/' or '\\' or ':' or '*' or '?' or '"' or '<' or '>' or '|' || invalid.Contains(ch) ? '_' : ch)
            .ToArray())
            .Trim(' ', '.');

        if (string.IsNullOrWhiteSpace(cleaned))
        {
            cleaned = DefaultFilePrefix;
        }

        if (cleaned.Length > 100)
        {
            cleaned = cleaned[..100].TrimEnd(' ', '.');
            if (string.IsNullOrWhiteSpace(cleaned))
            {
                cleaned = DefaultFilePrefix;
            }
        }

        if (!hasCustomName)
        {
            cleaned = $"{cleaned}_{DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss", CultureInfo.InvariantCulture)}";
        }

        var candidate = Path.Combine(folder, $"{cleaned}.mp4");
        var suffix = 2;
        while (File.Exists(candidate))
        {
            candidate = Path.Combine(folder, string.Create(CultureInfo.InvariantCulture, $"{cleaned}_{suffix}.mp4"));
            suffix++;
        }

        return candidate;
    }

    private async Task<Dictionary<string, MediaProbeResult>> ProbeFilesAsync(
        IReadOnlyList<SceneItemRequest> items,
        CancellationToken cancellationToken)
    {
        var probes = new Dictionary<string, MediaProbeResult>(StringComparer.Ordinal);
        foreach (var item in items.Where(item => item.SourceKind == SourceKind.File))
        {
            var path = Path.GetFullPath(StreamingService.NormalizeUserPath(item.SourceTarget));
            if (probes.ContainsKey(path))
            {
                continue;
            }

            try
            {
                probes[path] = await _probe.ProbeAsync(path, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not probe recording input file {Path}", path);
            }
        }

        return probes;
    }

    private async Task<List<FfmpegCompositionItem>> BuildCompositionItemsAsync(
        IReadOnlyList<SceneItemRequest> items,
        IReadOnlyDictionary<string, MediaProbeResult> fileProbes,
        CancellationToken cancellationToken)
    {
        var result = new List<FfmpegCompositionItem>(items.Count);

        foreach (var item in items)
        {
            if (item.SourceKind == SourceKind.File)
            {
                var fullPath = Path.GetFullPath(StreamingService.NormalizeUserPath(item.SourceTarget));
                var hasProbe = fileProbes.TryGetValue(fullPath, out var probe);
                var input = hasProbe
                    ? _proxies.Resolve(fullPath, probe!, item.Width, item.Height)
                    : new MediaInput(fullPath, false);
                var audioEnabled = item.AudioEnabled && hasProbe && probe!.HasAudio;

                result.Add(new FfmpegCompositionItem(
                    SourceKind.File,
                    input.Path,
                    item.X,
                    item.Y,
                    item.Width,
                    item.Height,
                    audioEnabled,
                    input.HardwareDecoding));
                continue;
            }

            if (item.SourceKind.IsOverlay())
            {
                OverlayMedia overlayMedia;
                try
                {
                    var probe = await _probe.ProbeAsync(item.SourceTarget, cancellationToken).ConfigureAwait(false);
                    overlayMedia = OverlayMedia.Of(probe);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _logger.LogWarning(ex, "Could not probe recording overlay {Path}", item.SourceTarget);
                    overlayMedia = OverlayMedia.Still;
                }

                result.Add(new FfmpegCompositionItem(
                    SourceKind.Overlay,
                    item.SourceTarget,
                    item.X,
                    item.Y,
                    item.Width,
                    item.Height,
                    AudioEnabled: false,
                    Overlay: overlayMedia));
                continue;
            }

            result.Add(new FfmpegCompositionItem(
                item.SourceKind,
                item.SourceTarget,
                item.X,
                item.Y,
                item.Width,
                item.Height,
                item.AudioEnabled));
        }

        return result;
    }

    private static TimeSpan? LongestFileDuration(
        IReadOnlyList<FfmpegCompositionItem> items,
        IReadOnlyDictionary<string, MediaProbeResult> probes)
    {
        var seconds = items
            .Where(item => item.Kind == SourceKind.File)
            .Select(item => probes.TryGetValue(item.Target, out var probe) ? probe.DurationSeconds : 0d)
            .Where(value => value > 0)
            .DefaultIfEmpty(0d)
            .Max();

        return seconds > 0 ? TimeSpan.FromSeconds(seconds) : null;
    }

    private async Task<string?> ResolveVideoEncoderAsync(CancellationToken cancellationToken)
    {
        try
        {
            return await _tuning.HardwareEncoderAsync().WaitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not determine hardware encoder; falling back to libx264");
            return null;
        }
    }

    private async Task MonitorSessionAsync(ActiveRecording session)
    {
        var stdoutTask = ReadProgressAsync(session);
        var stderrTask = FfmpegProcessLog.ReadAsync(
            session.Process.StandardError,
            _logger,
            "recording",
            "recorder",
            session.OutputPath);

        var exitCode = -1;
        var stderr = string.Empty;

        try
        {
            await session.Process.WaitForExitAsync().ConfigureAwait(false);
            exitCode = session.Process.ExitCode;
            await stdoutTask.ConfigureAwait(false);
            stderr = await stderrTask.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Recording monitor failed for {OutputPath}", session.OutputPath);
            stderr = string.IsNullOrWhiteSpace(stderr) ? ex.Message : stderr;
        }
        finally
        {
            session.WebpInputs.Dispose();
            session.Process.Dispose();

            lock (_stateLock)
            {
                if (ReferenceEquals(_active, session))
                {
                    _active = null;
                }

                var stoppedCleanly = session.StopRequested || exitCode == 0;
                if (stoppedCleanly && File.Exists(session.OutputPath))
                {
                    _lastSavedPath = session.OutputPath;
                    _lastError = null;
                    _logger.LogInformation("Local recording saved to {OutputPath}", session.OutputPath);
                }
                else if (!session.StopRequested && exitCode != 0)
                {
                    _lastError = string.IsNullOrWhiteSpace(stderr)
                        ? $"ffmpeg exited with code {exitCode}"
                        : stderr.Trim();
                    _logger.LogError("Local recording failed ({ExitCode}): {Error}", exitCode, _lastError);
                }
            }
        }
    }

    private static async Task ReadProgressAsync(ActiveRecording session)
    {
        const string timeKey = "out_time_us=";
        const string sizeKey = "total_size=";

        try
        {
            while (await session.Process.StandardOutput.ReadLineAsync().ConfigureAwait(false) is { } line)
            {
                if (line.StartsWith(timeKey, StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(timeKey.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var us)
                    && us >= 0)
                {
                    Interlocked.Exchange(ref session.ProgressMilliseconds, us / 1000);
                }
                else if (line.StartsWith(sizeKey, StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(sizeKey.Length), NumberStyles.Integer, CultureInfo.InvariantCulture, out var bytes)
                    && bytes >= 0)
                {
                    Interlocked.Exchange(ref session.ReportedBytes, bytes);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or InvalidOperationException)
        {
            // Process exited or closed stdout.
        }
    }

    private static long? TryReadFileSize(string path)
    {
        try
        {
            var info = new FileInfo(path);
            return info.Exists ? info.Length : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    private static void KillQuietly(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
        }
    }

    private sealed class ActiveRecording(
        Process process,
        WebpOverlayInputs webpInputs,
        string outputPath,
        string outputFolder,
        string name,
        int width,
        int height,
        double frameRate)
    {
        public Process Process { get; } = process;
        public WebpOverlayInputs WebpInputs { get; } = webpInputs;
        public string OutputPath { get; } = outputPath;
        public string OutputFolder { get; } = outputFolder;
        public string Name { get; } = name;
        public int Width { get; } = width;
        public int Height { get; } = height;
        public double FrameRate { get; } = frameRate;
        public long StartedTicks { get; } = Environment.TickCount64;
        public long ProgressMilliseconds;
        public long ReportedBytes;
        public volatile bool StopRequested;
        public Task? MonitorTask { get; set; }
    }
}
