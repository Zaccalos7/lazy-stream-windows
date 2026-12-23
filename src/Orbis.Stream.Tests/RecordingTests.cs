using System.Diagnostics;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;
using Orbis.Stream.Core.Contracts;
using Orbis.Stream.Core.Domain;
using Orbis.Stream.Core.Services;
using Orbis.Stream.Core.Streaming;
using Xunit.Abstractions;

namespace Orbis.Stream.Tests;

public sealed class RecordingTests : IAsyncLifetime
{
    private static readonly JsonSerializerOptions Web = new(JsonSerializerDefaults.Web);

    private TestHostRunner _host = null!;
    private readonly ITestOutputHelper _output;

    public RecordingTests(ITestOutputHelper output) => _output = output;

    public Task InitializeAsync()
    {
        _host = TestHostRunner.Start(Tool("ffmpeg"), Tool("ffprobe"));
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _host.DisposeAsync().AsTask();

    [Fact]
    public void BuildRecording_LeavesStdinOpen_UsesMp4AndMixesEnabledAudio()
    {
        var items = new[]
        {
            new FfmpegCompositionItem(SourceKind.Screen, "desktop", 0, 0, 1920, 1080, AudioEnabled: false),
            new FfmpegCompositionItem(SourceKind.Microphone, "audio=Mic", 0, 0, 0, 0, AudioEnabled: true)
        };

        var args = FfmpegCommandBuilder.BuildRecording(new FfmpegRecordingRequest(
            items,
            "/tmp/out.mp4",
            1920,
            1080,
            30d));
        var command = string.Join(' ', args);

        Assert.DoesNotContain("-nostdin", args);
        Assert.Contains("-progress", args);
        Assert.Contains("-c:v libx264", command, StringComparison.Ordinal);
        Assert.Contains("-pix_fmt yuv420p", command, StringComparison.Ordinal);
        Assert.Contains("-r 30", command, StringComparison.Ordinal);
        Assert.Contains("-fps_mode cfr", command, StringComparison.Ordinal);
        Assert.Contains("-map [orbisv]", command, StringComparison.Ordinal);
        Assert.Contains("-map [orbisa]", command, StringComparison.Ordinal);
        Assert.Contains("-c:a aac -b:a 192000 -ar 48000", command, StringComparison.Ordinal);
        Assert.EndsWith("-f mp4 /tmp/out.mp4", command, StringComparison.Ordinal);
    }

    [Fact]
    public void BuildRecording_OmitsAudioWhenDisabled_AndSupportsHardwareEncoders()
    {
        var items = new[]
        {
            new FfmpegCompositionItem(SourceKind.Screen, "desktop", 0, 0, 1280, 720, AudioEnabled: false)
        };

        foreach (var (encoder, expectedFlag) in new[]
        {
            ("h264_nvenc", "-c:v h264_nvenc -preset p4 -rc vbr -cq 21 -b:v 0"),
            ("h264_qsv", "-c:v h264_qsv -preset veryfast -global_quality 21"),
            ("h264_amf", "-c:v h264_amf -quality balanced -rc cqp -qp_i 20 -qp_p 22")
        })
        {
            var args = FfmpegCommandBuilder.BuildRecording(new FfmpegRecordingRequest(
                items, "/tmp/out.mp4", 1280, 720, 60d, encoder));
            var command = string.Join(' ', args);

            Assert.Contains(expectedFlag, command, StringComparison.Ordinal);
            Assert.DoesNotContain("-c:a", args);
            Assert.DoesNotContain("-map [orbisa]", command, StringComparison.Ordinal);
        }
    }

    [Fact]
    public void BuildRecording_RejectsInvalidRequests()
    {
        var micOnly = new[] { new FfmpegCompositionItem(SourceKind.Microphone, "audio=Mic", 0, 0, 0, 0, true) };
        var valid = new[] { new FfmpegCompositionItem(SourceKind.Screen, "desktop", 0, 0, 1280, 720, false) };

        Assert.Throws<ArgumentException>(() => FfmpegCommandBuilder.BuildRecording(
            new FfmpegRecordingRequest(valid, "   ", 1280, 720, 30d)));
        Assert.Throws<ArgumentException>(() => FfmpegCommandBuilder.BuildRecording(
            new FfmpegRecordingRequest(micOnly, "/tmp/out.mp4", 1280, 720, 30d)));
        Assert.Throws<ArgumentException>(() => FfmpegCommandBuilder.BuildRecording(
            new FfmpegRecordingRequest(valid, "/tmp/out.mp4", 0, 720, 30d)));
    }

    [Fact]
    public void ResolveOutputPath_SanitizesNamesAndAvoidsCollisions()
    {
        var folder = Path.Combine(_host.DataDirectory, "rec-names");
        Directory.CreateDirectory(folder);

        var named = RecordingService.ResolveOutputPath(folder, "Demo/Clip:01.mp4", null);
        Assert.Equal(Path.Combine(folder, "Demo_Clip_01.mp4"), named);

        File.WriteAllText(named, "occupied");
        var collision = RecordingService.ResolveOutputPath(folder, "Demo/Clip:01.mp4", null);
        Assert.Equal(Path.Combine(folder, "Demo_Clip_01_2.mp4"), collision);

        var auto = RecordingService.ResolveOutputPath(folder, null, "My Scene");
        Assert.StartsWith(Path.Combine(folder, "My Scene_"), auto, StringComparison.Ordinal);
        Assert.EndsWith(".mp4", auto, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Api_ValidatesRecordingRequestsAndReportsDefaultFolder()
    {
        var initial = await _host.Client.GetFromJsonAsync<RecordingSnapshot>("/recording/status", Web);
        Assert.NotNull(initial);
        Assert.False(initial.IsRecording);
        Assert.False(string.IsNullOrWhiteSpace(initial.DefaultOutputFolder));

        using var idleStop = await _host.Client.PostAsync("/recording/stop", null);
        Assert.Equal(HttpStatusCode.OK, idleStop.StatusCode);
        var stopped = await idleStop.Content.ReadFromJsonAsync<RecordingActionResponse>(Web);
        Assert.False(stopped!.Recording.IsRecording);

        var tempFile = Path.Combine(_host.DataDirectory, "clip.mp4");
        await File.WriteAllBytesAsync(tempFile, [1, 2, 3]);
        var outputFolder = Path.Combine(_host.DataDirectory, "out");

        // Empty scene
        using (var r = await _host.Client.PostAsJsonAsync("/recording/start",
            new StartRecordingRequest("Empty", 1280, 720, 30, outputFolder, null, [])))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        // Audio-only scene
        using (var r = await _host.Client.PostAsJsonAsync("/recording/start",
            new StartRecordingRequest("Mic", 1280, 720, 30, outputFolder, null,
                [new SceneItemRequest(SourceKind.Microphone, "audio=Mic", "Mic", 0, 0, 0, 0, true)])))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        // Duplicate source
        using (var r = await _host.Client.PostAsJsonAsync("/recording/start",
            new StartRecordingRequest("Dup", 1280, 720, 30, outputFolder, null,
                [
                    new SceneItemRequest(SourceKind.File, tempFile, "A", 0, 0, 640, 360, false),
                    new SceneItemRequest(SourceKind.File, tempFile, "B", 640, 0, 640, 360, false)
                ])))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        // Duplicate microphone across camera + standalone mic
        using (var r = await _host.Client.PostAsJsonAsync("/recording/start",
            new StartRecordingRequest("DupMic", 1280, 720, 30, outputFolder, null,
                [
                    new SceneItemRequest(SourceKind.Camera, "video=Cam:audio=Mic", "Cam", 0, 0, 640, 360, true),
                    new SceneItemRequest(SourceKind.Microphone, "audio=Mic", "Mic", 0, 0, 0, 0, true)
                ])))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        // Unknown overlay
        using (var r = await _host.Client.PostAsJsonAsync("/recording/start",
            new StartRecordingRequest("BadOverlay", 1280, 720, 30, outputFolder, null,
                [new SceneItemRequest(SourceKind.Overlay, "/nonexistent/overlay.png", "O", 0, 0, 100, 100, false)])))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        // Missing file
        using (var r = await _host.Client.PostAsJsonAsync("/recording/start",
            new StartRecordingRequest("Missing", 1280, 720, 30, outputFolder, null,
                [new SceneItemRequest(SourceKind.File, "/nonexistent/clip.mp4", "Clip", 0, 0, 640, 360, false)])))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }

        // Non-rooted folder
        using (var r = await _host.Client.PostAsJsonAsync("/recording/start",
            new StartRecordingRequest("RelDir", 1280, 720, 30, "relative/folder", null,
                [new SceneItemRequest(SourceKind.File, tempFile, "Clip", 0, 0, 1280, 720, false)])))
        {
            Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        }
    }

    [Fact]
    public async Task Pages_RenderRecordTabLocalizedAndRecordComposerPage()
    {
        using var enPage = await _host.Client.GetAsync("/orbis/mainMenu");
        enPage.EnsureSuccessStatusCode();
        var enHtml = await enPage.Content.ReadAsStringAsync();
        Assert.Contains("href=\"/orbis/mainRecord\"", enHtml, StringComparison.Ordinal);
        Assert.Contains(">Record<", enHtml, StringComparison.Ordinal);

        using var chooseIt = new HttpRequestMessage(HttpMethod.Get, "/orbis/lang/it");
        using var chosen = await _host.NoRedirectClient.SendAsync(chooseIt);
        var cookie = chosen.Headers.GetValues("Set-Cookie").Single().Split(";")[0];

        using var itReq = new HttpRequestMessage(HttpMethod.Get, "/orbis/mainMenu");
        itReq.Headers.Add("Cookie", cookie);
        using var itPage = await _host.NoRedirectClient.SendAsync(itReq);
        itPage.EnsureSuccessStatusCode();
        var itHtml = await itPage.Content.ReadAsStringAsync();
        Assert.Contains("href=\"/orbis/mainRecord\"", itHtml, StringComparison.Ordinal);
        Assert.Contains(">Registra<", itHtml, StringComparison.Ordinal);

        using var recPage = await _host.Client.GetAsync("/orbis/mainRecord");
        recPage.EnsureSuccessStatusCode();
        var recHtml = await recPage.Content.ReadAsStringAsync();
        Assert.Contains("data-mode=\"record\"", recHtml, StringComparison.Ordinal);
        Assert.Contains("id=\"record-save-dialog\"", recHtml, StringComparison.Ordinal);
        Assert.Contains("data-browse-folder", recHtml, StringComparison.Ordinal);
        Assert.Contains("data-record-default-folder", recHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Recording_ComposesVideoAndOverlay_WritesValidMp4_AndStopsGracefully()
    {
        var ffmpeg = Tool("ffmpeg");
        var ffprobe = Tool("ffprobe");
        if (ffmpeg is null || ffprobe is null)
        {
            _output.WriteLine("ffmpeg/ffprobe are not installed: the recording integration test is skipped.");
            return;
        }

        var sourceDir = Path.Combine(_host.DataDirectory, "sources");
        var outputDir = Path.Combine(_host.DataDirectory, "recordings");
        Directory.CreateDirectory(sourceDir);

        var sourceClip = Path.Combine(sourceDir, "input.mp4");
        await RunAsync(ffmpeg,
            $"-y -f lavfi -i testsrc2=size=320x180:rate=15 -f lavfi -i sine=frequency=440:sample_rate=44100 -t 15 -pix_fmt yuv420p -c:v libx264 -c:a aac \"{sourceClip}\"");

        var overlayPng = TestPictures.Png(64, 32, (x, _) => x < 32 ? (255, 0, 0, 255) : (0, 0, 0, 0));
        var overlay = await UploadOverlayAsync("badge.png", overlayPng);

        var request = new StartRecordingRequest(
            Name: "Integration Recording",
            Width: 640,
            Height: 360,
            FrameRate: 30d,
            OutputFolder: outputDir,
            FileName: "my-clip",
            Items:
            [
                new SceneItemRequest(SourceKind.File, sourceClip, "Clip", 0, 0, 640, 360, AudioEnabled: true),
                new SceneItemRequest(SourceKind.Overlay, overlay.Path, "Badge", 16, 16, 128, 64, AudioEnabled: false)
            ]);

        using var startResponse = await _host.Client.PostAsJsonAsync("/recording/start", request);
        Assert.Equal(HttpStatusCode.Created, startResponse.StatusCode);
        var started = await startResponse.Content.ReadFromJsonAsync<RecordingActionResponse>(Web);
        Assert.NotNull(started);
        Assert.True(started.Recording.IsRecording);

        // Concurrent start is rejected with 409 Conflict
        using var conflictResponse = await _host.Client.PostAsJsonAsync("/recording/start", request);
        Assert.Equal(HttpStatusCode.Conflict, conflictResponse.StatusCode);

        // Wait until ffmpeg has written some frames and bytes to the MP4 file
        RecordingSnapshot? activeStatus = null;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (DateTime.UtcNow < deadline)
        {
            activeStatus = await _host.Client.GetFromJsonAsync<RecordingSnapshot>("/recording/status", Web);
            if (activeStatus is { IsRecording: true, FileSizeBytes: > 0 } && activeStatus.ElapsedMilliseconds >= 400)
            {
                break;
            }

            await Task.Delay(200);
        }

        Assert.NotNull(activeStatus);
        Assert.True(activeStatus.IsRecording);

        // Active page indicators
        var activeRecordPage = await _host.Client.GetStringAsync("/orbis/mainRecord");
        Assert.Contains("data-record-active=\"1\"", activeRecordPage, StringComparison.Ordinal);
        var activeMenuPage = await _host.Client.GetStringAsync("/orbis/mainMenu");
        Assert.Contains("nav-record-dot", activeMenuPage, StringComparison.Ordinal);

        // Stop gracefully via stdin 'q'
        using var stopResponse = await _host.Client.PostAsync("/recording/stop", null);
        Assert.Equal(HttpStatusCode.OK, stopResponse.StatusCode);
        var stopped = await stopResponse.Content.ReadFromJsonAsync<RecordingActionResponse>(Web);
        Assert.NotNull(stopped);
        Assert.False(stopped.Recording.IsRecording);
        Assert.Null(stopped.Recording.LastError);

        var savedPath = stopped.Recording.LastSavedPath;
        Assert.False(string.IsNullOrWhiteSpace(savedPath));
        Assert.EndsWith("my-clip.mp4", savedPath, StringComparison.Ordinal);
        Assert.True(File.Exists(savedPath));
        Assert.True(new FileInfo(savedPath!).Length > 0);

        // Verify valid MP4 container and video/audio streams using ffprobe
        var probe = await _host.Services.GetRequiredService<FfmpegProbe>()
            .ProbeAsync(savedPath!, CancellationToken.None);
        Assert.Equal(640, probe.Width);
        Assert.Equal(360, probe.Height);
        Assert.True(probe.HasAudio);
        Assert.True(probe.DurationSeconds > 0);
    }

    private async Task<OverlayEntry> UploadOverlayAsync(string name, byte[] bytes)
    {
        var file = new ByteArrayContent(bytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("application/octet-stream");
        var form = new MultipartFormDataContent { { file, "file", name } };
        using var response = await _host.Client.PostAsync("/scene/overlays", form);
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<OverlayEntry>(Web))!;
    }

    private static async Task RunAsync(string fileName, string arguments)
    {
        using var process = Process.Start(new ProcessStartInfo(fileName, arguments)
        {
            RedirectStandardError = true,
            UseShellExecute = false
        }) ?? throw new InvalidOperationException($"Unable to start {fileName}");

        var error = await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode == 0, $"{fileName} {arguments} failed: {error}");
    }

    private static string? Tool(string name) =>
        (Environment.GetEnvironmentVariable("PATH") ?? string.Empty)
            .Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries)
            .Select(directory => Path.Combine(directory, name))
            .FirstOrDefault(File.Exists);
}
