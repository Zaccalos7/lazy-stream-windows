using System.Net;
using Microsoft.AspNetCore.Builder;
using Microsoft.Extensions.DependencyInjection;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using System.Text.RegularExpressions;
using Orbis.Stream.Core.Configuration;
using Orbis.Stream.Core.Data;
using Orbis.Stream.Core.Domain;
using Orbis.Stream.Core.Hosting;
using Orbis.Stream.Core.Services;
using Orbis.Stream.Core.Streaming;
using Orbis.Stream.Core.SystemInfo;

namespace Orbis.Stream.Tests;

/// <summary>Boots the production host on a free port with a temporary data directory.</summary>
public sealed class TestHostRunner : IAsyncDisposable
{
    private WebApplication? _host;

    private TestHostRunner(WebApplication host, string dataDirectory, int port, string webRootPath)
    {
        _host = host;
        DataDirectory = dataDirectory;
        Port = port;
        WebRootPath = webRootPath;
        Client = CreateClient();
        NoRedirectClient = CreateClient(allowAutoRedirect: false);
    }

    public string DataDirectory { get; }

    public int Port { get; }

    public string WebRootPath { get; }

    public HttpClient Client { get; }

    public HttpClient NoRedirectClient { get; }

    /// <summary>The services of the running host, so that a test can ring the bell as the app does.</summary>
    public IServiceProvider Services => _host!.Services;

    public static TestHostRunner Start(string? ffmpegPath = null, string? ffprobePath = null)
    {
        var dataDirectory = Path.Combine(Path.GetTempPath(), "orbis-e2e", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(dataDirectory);
        var port = FreePort();
        var webRootPath = Path.Combine(AppContext.BaseDirectory, "WebRoot");
        Directory.CreateDirectory(webRootPath);
        File.WriteAllText(
            Path.Combine(webRootPath, "index.html"),
            "<!doctype html><html><head><base href=\"/orbis/\"></head><body>orbis</body></html>");

        var environment = new Dictionary<string, string?>(StringComparer.Ordinal)
        {
            [OrbisRuntimeOptions.FfmpegEnvironmentVariable] = ffmpegPath ?? "ffmpeg-not-installed",
            [OrbisRuntimeOptions.FfprobeEnvironmentVariable] = ffprobePath ?? "ffprobe-not-installed"
        };

        var options = OrbisRuntimeOptions.Resolve(
            [$"--port={port}", $"--data-dir={dataDirectory}", $"--web-root={webRootPath}"],
            environment);

        options.EnsureDirectories();
        var host = OrbisHost.Create(options);
        host.StartAsync().GetAwaiter().GetResult();
        return new TestHostRunner(host, dataDirectory, port, webRootPath);
    }

    public async ValueTask DisposeAsync()
    {
        Client.Dispose();
        NoRedirectClient.Dispose();
        if (_host is not null)
        {
            // What the shell does on exit (App.ShutdownHostAsync): a live a test left on air - one
            // that failed half way - is stopped with the host. A picture of the scene deck has no
            // end of its own, and its ffmpeg would otherwise outlive the test run.
            await _host.Services.GetRequiredService<RecordingService>().StopAsync();
            await _host.Services.GetRequiredService<StreamingSessionRegistry>().StopAllAsync();
            _host.Services.GetRequiredService<StreamingService>().Shutdown();

            using var shutdown = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            await _host.StopAsync(shutdown.Token);
            await _host.DisposeAsync();
        }

        Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
        try
        {
            Directory.Delete(DataDirectory, recursive: true);
        }
        catch (IOException)
        {
            // Best effort cleanup of the temporary directory.
        }
    }

    private HttpClient CreateClient(bool allowAutoRedirect = true) => new(new HttpClientHandler
    {
        AllowAutoRedirect = allowAutoRedirect
    })
    {
        BaseAddress = new Uri($"http://localhost:{Port}"),
        Timeout = TimeSpan.FromSeconds(20)
    };

    private static int FreePort()
    {
        using var listener = new System.Net.Sockets.TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((System.Net.IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        return port;
    }
}

/// <summary>
/// Boots the real in-process host (same <see cref="OrbisHost"/> used by the WPF shell) on a free
/// port with a temporary data directory and exercises the HTTP contract the React build relies on.
/// </summary>
public sealed class ApplicationFixture : IAsyncLifetime
{
    private TestHostRunner _runner = null!;

    public string DataDirectory => _runner.DataDirectory;

    public int Port => _runner.Port;

    public HttpClient Client => _runner.Client;

    public HttpClient NoRedirectClient => _runner.NoRedirectClient;

    public IServiceProvider Services => _runner.Services;

    public string WebRootPath => _runner.WebRootPath;

    public Task InitializeAsync()
    {
        _runner = TestHostRunner.Start();
        return Task.CompletedTask;
    }

    public Task DisposeAsync() => _runner.DisposeAsync().AsTask();
}

public sealed class EndToEndApiTests : IClassFixture<ApplicationFixture>
{
    private const int TwitchVideoSettingId = 1;

    private readonly ApplicationFixture _fixture;

    public EndToEndApiTests(ApplicationFixture fixture) => _fixture = fixture;

    [Fact]
    public async Task TheDefaultSettingsAreNamedAfterTheirPlatform()
    {
        // Two default settings both called "test" are impossible to tell apart in the wizard and in
        // the settings, so the name is the platform they are for.
        using var response = await _fixture.Client.GetAsync("/video-setting/getVideoSettings");
        var settings = await response.Content.ReadFromJsonAsync<JsonElement>();

        var defaults = settings.EnumerateArray()
            .Where(setting => setting.GetProperty("isDefaultConfiguration").GetBoolean())
            .ToDictionary(
                setting => setting.GetProperty("defaultPlatformConfiguration").GetString() ?? string.Empty,
                setting => setting.GetProperty("title").GetString() ?? string.Empty);

        Assert.Equal("Default Twitch", defaults["Twitch"]);
        Assert.Equal("Default Youtube", defaults["Youtube"]);
        Assert.All(defaults.Values, title => Assert.False(string.Equals(title, "test", StringComparison.OrdinalIgnoreCase)));

        // And the name is what the wizard shows, next to the platform.
        using var page = await _fixture.Client.GetAsync("/orbis/mainLive?start=1");
        var body = await page.Content.ReadAsStringAsync();

        Assert.Contains("Default Twitch", body, StringComparison.Ordinal);
        Assert.Contains("Default Youtube", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ANewScene_KeepsItsSourcesAndAnswersWithItsId()
    {
        // The desktop and one monitor are two sources of the same kind: both on one canvas is the
        // layout of anyone streaming a second screen with the whole desktop behind it.
        var scene = new
        {
            pkid = (long?)null,
            name = "Desktop + webcam",
            width = 1920,
            height = 1080,
            items = new object[]
            {
                new { sourceKind = 1, sourceTarget = "desktop", label = "Desktop", x = 0, y = 0, width = 1920, height = 1080, audioEnabled = false },
                new { sourceKind = 1, sourceTarget = "monitor:1920,0,1280x1024", label = "Screen 2", x = 0, y = 0, width = 640, height = 512, audioEnabled = false },
                new { sourceKind = 2, sourceTarget = "video=Integrated Camera", label = "Webcam", x = 1440, y = 810, width = 480, height = 270, audioEnabled = false },
                new { sourceKind = 3, sourceTarget = "audio=Microphone", label = "Mic", x = 0, y = 0, width = 0, height = 0, audioEnabled = true }
            }
        };

        using var saved = await _fixture.Client.PostAsJsonAsync("/scene/save", scene);
        Assert.Equal(HttpStatusCode.Created, saved.StatusCode);
        var pkid = (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pkid").GetInt64();
        Assert.True(pkid > 0);

        using var read = await _fixture.Client.GetAsync($"/scene/{pkid}");
        var stored = await read.Content.ReadFromJsonAsync<JsonElement>();
        var targets = stored.GetProperty("items").EnumerateArray()
            .Select(item => item.GetProperty("sourceTarget").GetString())
            .ToList();

        // In the order they were stacked: the order ffmpeg lays them over each other.
        Assert.Equal(["desktop", "monitor:1920,0,1280x1024", "video=Integrated Camera", "audio=Microphone"], targets);

        // The same camera twice is still refused: dshow cannot open one device twice.
        using var duplicated = await _fixture.Client.PostAsJsonAsync("/scene/save", new
        {
            pkid = (long?)null,
            name = "Twice",
            width = 1920,
            height = 1080,
            items = new object[] { scene.items[2], scene.items[2] }
        });
        Assert.False(duplicated.IsSuccessStatusCode);

        // A camera heard through its microphone keeps both in one target, and that microphone
        // cannot also be on the canvas on its own: it would be the same device opened twice.
        var webcamWithMic = new { sourceKind = 2, sourceTarget = "video=Integrated Camera:audio=Microphone", label = "Webcam", x = 0, y = 0, width = 1920, height = 1080, audioEnabled = true };
        using var heard = await _fixture.Client.PostAsJsonAsync("/scene/save", new
        {
            pkid = (long?)null,
            name = "Webcam with its microphone",
            width = 1920,
            height = 1080,
            items = new object[] { webcamWithMic }
        });
        Assert.Equal(HttpStatusCode.Created, heard.StatusCode);

        using var micTwice = await _fixture.Client.PostAsJsonAsync("/scene/save", new
        {
            pkid = (long?)null,
            name = "Microphone twice",
            width = 1920,
            height = 1080,
            items = new object[] { webcamWithMic, scene.items[3] }
        });
        Assert.False(micTwice.IsSuccessStatusCode);
    }

    /// <summary>
    /// A layout is a skeleton: whatever source comes with a slot is dropped and only the rectangle
    /// stays, so a file that is not there is no reason to refuse it. The scene a live is filled
    /// with is saved apart and never listed with the layouts.
    /// </summary>
    [Fact]
    public async Task ALayout_KeepsOnlyItsSlots_AndTheScenesOfTheLivesAreNotListed()
    {
        using var layout = await _fixture.Client.PostAsJsonAsync("/scene/save", new
        {
            pkid = (long?)null,
            name = "Full + corner",
            width = 1920,
            height = 1080,
            isLayout = true,
            items = new object[]
            {
                new { sourceKind = 0, sourceTarget = "C:\\nowhere\\missing.mp4", label = "Main", x = 0, y = 0, width = 1920, height = 1080, audioEnabled = true },
                new { sourceKind = 2, sourceTarget = "video=Cam", label = "Corner", x = 1440, y = 20, width = 460, height = 260, audioEnabled = false }
            }
        });
        Assert.Equal(HttpStatusCode.Created, layout.StatusCode);
        var layoutPkid = (await layout.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pkid").GetInt64();

        using var live = await _fixture.Client.PostAsJsonAsync("/scene/save", new
        {
            pkid = (long?)null,
            name = "Tonight",
            width = 1920,
            height = 1080,
            items = new object[]
            {
                new { sourceKind = 1, sourceTarget = "desktop", label = "Desktop", x = 0, y = 0, width = 1920, height = 1080, audioEnabled = false }
            }
        });
        Assert.Equal(HttpStatusCode.Created, live.StatusCode);
        var livePkid = (await live.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pkid").GetInt64();

        var listed = await _fixture.Client.GetFromJsonAsync<JsonElement>("/scene/layouts");
        var pkids = listed.EnumerateArray().Select(entry => entry.GetProperty("pkid").GetInt64()).ToList();
        Assert.Contains(layoutPkid, pkids);
        Assert.DoesNotContain(livePkid, pkids);

        var stored = listed.EnumerateArray().Single(entry => entry.GetProperty("pkid").GetInt64() == layoutPkid);
        Assert.True(stored.GetProperty("isLayout").GetBoolean());
        var slots = stored.GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(["Main", "Corner"], slots.Select(slot => slot.GetProperty("label").GetString()));
        Assert.All(slots, slot => Assert.Equal(string.Empty, slot.GetProperty("sourceTarget").GetString()));
        Assert.All(slots, slot => Assert.False(slot.GetProperty("audioEnabled").GetBoolean()));

        // Saving the scene of a live over the layout it came from makes a new scene instead.
        using var over = await _fixture.Client.PostAsJsonAsync("/scene/save", new
        {
            pkid = layoutPkid,
            name = "Tonight 2",
            width = 1920,
            height = 1080,
            items = new object[]
            {
                new { sourceKind = 1, sourceTarget = "desktop", label = "Desktop", x = 0, y = 0, width = 1920, height = 1080, audioEnabled = false }
            }
        });
        Assert.Equal(HttpStatusCode.Created, over.StatusCode);
        Assert.NotEqual(layoutPkid, (await over.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("pkid").GetInt64());
        var again = await _fixture.Client.GetFromJsonAsync<JsonElement>($"/scene/{layoutPkid}");
        Assert.Equal("Full + corner", again.GetProperty("name").GetString());
    }

    /// <summary>
    /// The setting of a row is opened as it is and saved where it is. Only a setting the row does
    /// not own alone (here the seeded Twitch default, which every live may use) is copied first, so
    /// editing a live never edits the default under the other lives.
    /// </summary>
    [Fact]
    public void LinkingASetting_EditsTheOneOfTheRow_AndCopiesASharedOneOnce()
    {
        var settings = _fixture.Services.GetRequiredService<VideoSettingService>();
        var settingRepository = _fixture.Services.GetRequiredService<Orbis.Stream.Core.Data.VideoSettingRepository>();
        var videoRepository = _fixture.Services.GetRequiredService<Orbis.Stream.Core.Data.VideoRepository>();

        var twitch = settingRepository.FindByIsDefaultConfigurationTrueAndDefaultPlatformConfiguration("Twitch")[0];
        var pkid = videoRepository.Insert(new Orbis.Stream.Core.Domain.VideoEntity
        {
            Name = "link-row",
            VideoPath = "/videos/link-row.mp4",
            Extension = "mp4",
            ChannelName = "link-channel",
            StartDateLive = DateTime.Now,
            VideoSettingId = twitch.Id
        });

        // The dialog opens on what the row streams with, not on a blank form.
        var opened = settings.FindSettingOf(pkid, null);
        Assert.NotNull(opened);
        Assert.Equal(twitch.Id, opened!.Id);

        // The default is shared: the first save gives the row a copy and leaves the default alone.
        // Through the form, the way the dialog sends it.
        var form = Orbis.Stream.Core.Pages.VideoSettingForm.From(opened);
        form.Title = "Mine";
        settings.LinkAndSaveSettingsVideo(form.ToRequest(), pkid);
        var copy = videoRepository.FindByPkid(pkid)!.VideoSettingId;
        Assert.NotEqual(twitch.Id, copy);
        Assert.Equal(twitch.Title, settingRepository.FindById(twitch.Id!.Value)!.Title);

        // The copy is the row's own: the next save edits it instead of adding another one.
        var again = Orbis.Stream.Core.Pages.VideoSettingForm.From(settings.FindSettingOf(pkid, null)!);
        again.Title = "Mine again";
        settings.LinkAndSaveSettingsVideo(again.ToRequest(), pkid);
        Assert.Equal(copy, videoRepository.FindByPkid(pkid)!.VideoSettingId);
        Assert.Equal("Mine again", settingRepository.FindById(copy!.Value)!.Title);
    }

    [Fact]
    public void LowLatencySwitch_SurvivesASaveAndReadsBackAsItWasLeft()
    {
        var videoSettings = _fixture.Services.GetRequiredService<Orbis.Stream.Core.Services.VideoSettingService>();
        var settingRepository = _fixture.Services.GetRequiredService<Orbis.Stream.Core.Data.VideoSettingRepository>();
        var videoRepository = _fixture.Services.GetRequiredService<Orbis.Stream.Core.Data.VideoRepository>();

        videoSettings.SaveSettingsVideo(new Orbis.Stream.Core.Contracts.VideoSettingsRequest(
            null, "Low latency source", 27, "libx264", 0, 4_500_000, null, true, 2, [],
            "flv", new Orbis.Stream.Core.Contracts.AudioSettingsRequest(86018, 128_000),
            false, "custom", 1280, 720, 30));
        var source = settingRepository.FindByTitleAndPlatform("Low latency source", "custom")!;
        var pkid = videoRepository.Insert(new VideoEntity
        {
            Name = "low-latency-row",
            VideoPath = "/videos/low-latency-row.mp4",
            Extension = "mp4",
            ChannelName = "low-latency-channel",
            StartDateLive = DateTime.Now,
            VideoSettingId = source.Id
        });

        // A setting made before the switch existed opens with it on, the way it always was.
        var form = Orbis.Stream.Core.Pages.VideoSettingForm.From(videoSettings.FindSettingOf(pkid, null)!);
        Assert.True(form.LowLatency);

        // Off is what the user asked for, so the form has to leave it off and the next open see it.
        form.LowLatency = false;
        videoSettings.LinkAndSaveSettingsVideo(form.ToRequest(), pkid);

        var reopened = Orbis.Stream.Core.Pages.VideoSettingForm.From(videoSettings.FindSettingOf(pkid, null)!);
        Assert.False(reopened.LowLatency);

        // And it is what reaches the encoder, from the stored options of the setting it saved.
        var copy = videoRepository.FindByPkid(pkid)!.VideoSettingId;
        var stored = settingRepository.FindById(copy!.Value)!;
        var options = stored.VideoSettingsOptions.ToDictionary(option => option.Key!, option => option.Value);
        Assert.Equal("0", options[VideoSettingLatency.OptionKey]);
    }

    [Fact]
    public void FfmpegSenderSwitch_IsSavedAndSurvivesTheActiveToggle()
    {
        var settings = _fixture.Services.GetRequiredService<SettingService>();
        var repository = _fixture.Services.GetRequiredService<SettingRepository>();
        const string url = "rtmps://a.rtmps.youtube.com/live2";
        const string key = "ffmpeg-sender-switch-key";

        settings.AddNewConfiguration(new Orbis.Stream.Core.Contracts.SettingRequest(
            url, key, "youtube", "", null, true, "ffmpeg-sender-channel", false, 0, 0, FfmpegSender: true));
        var saved = repository.FindByStreamUrlAndStreamKey(url, key)!;
        Assert.True(saved.FfmpegSender);

        // The switch of the list only sends IsActive: the transport is left as it was.
        settings.ModifySetting(saved.Id, new Orbis.Stream.Core.Contracts.SettingRequest(null, null, null, null, null, false, null, false, 0, 0));
        Assert.True(repository.FindById(saved.Id)!.FfmpegSender);

        // The form sends it every time, and off is off (unless it's YouTube, then it's ignored and always true).
        settings.ModifySetting(saved.Id, new Orbis.Stream.Core.Contracts.SettingRequest(
            url, key, "youtube", "", null, null, "ffmpeg-sender-channel", false, 0, 0, FfmpegSender: false));
        Assert.True(repository.FindById(saved.Id)!.FfmpegSender);
    }

    [Fact]
    public void FfmpegSenderSwitch_IsOnForANewConfiguration()
    {
        var settings = _fixture.Services.GetRequiredService<SettingService>();
        var repository = _fixture.Services.GetRequiredService<SettingRepository>();
        const string youtube = "rtmps://a.rtmps.youtube.com/live2";
        const string twitch = "rtmp://live.twitch.tv/app";

        // An API caller that says nothing gets the ffmpeg delivery.
        settings.AddNewConfiguration(new Orbis.Stream.Core.Contracts.SettingRequest(
            youtube, "ffmpeg-default-key", "youtube", "", null, true, "ffmpeg-default-channel", false, 0, 0));
        Assert.True(repository.FindByStreamUrlAndStreamKey(youtube, "ffmpeg-default-key")!.FfmpegSender);

        // The switch also works for Twitch now.
        settings.AddNewConfiguration(new Orbis.Stream.Core.Contracts.SettingRequest(
            twitch, "ffmpeg-twitch-key", "twitch", "", null, true, "ffmpeg-twitch-channel", false, 0, 0, FfmpegSender: true));
        Assert.True(repository.FindByStreamUrlAndStreamKey(twitch, "ffmpeg-twitch-key")!.FfmpegSender);
    }

    [Fact]
    public async Task Root_RedirectsToTheClientRouter()
    {
        using var response = await _fixture.NoRedirectClient.GetAsync("/", HttpCompletionOption.ResponseHeadersRead);

        Assert.Equal(HttpStatusCode.Redirect, response.StatusCode);
        Assert.Equal("/orbis/mainMenu", response.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task StaticFiles_AreAlwaysRevalidated()
    {
        var stylesheet = Path.Combine(_fixture.WebRootPath, "css", "fluent.css");
        Directory.CreateDirectory(Path.GetDirectoryName(stylesheet)!);
        await File.WriteAllTextAsync(stylesheet, "body{}");

        using var response = await _fixture.Client.GetAsync("/css/fluent.css");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        Assert.True(response.Headers.CacheControl!.NoCache);
    }

    /// <summary>
    /// Which build is running and who wrote it, said in the foot of the bar and in full behind the
    /// dialog that opens from it. The numbers come from the attributes the build stamps, so a page
    /// that answers a version is a page that answers the one in the setup that installed it.
    /// </summary>
    [Fact]
    public async Task EveryPageSaysWhichBuildThisIsAndWhoWroteIt()
    {
        using var response = await _fixture.Client.GetAsync("/orbis/mainMenu");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var html = await response.Content.ReadAsStringAsync();

        Assert.Equal("Orbis Stream", AppInfo.Current.Name);
        Assert.Equal("Marco Amleto Guarino", AppInfo.Current.Author);

        // The version is the one the build stamped, without the commit the source link appends to
        // it: it is not written a second time anywhere, so a version bump cannot leave it behind.
        var informational = typeof(AppInfo).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        Assert.False(string.IsNullOrWhiteSpace(informational));
        Assert.Equal(informational!.Split('+')[0], AppInfo.Current.Version);
        Assert.Matches(@"^\d+\.\d+\.\d+", AppInfo.Current.Version);

        // The sidebar carries the mark of the application, the build and the author, and opens the
        // dialog that says the same in full.
        Assert.Contains("id=\"about-button\"", html, StringComparison.Ordinal);
        Assert.Contains($"<strong>{AppInfo.Current.NameAndVersion}</strong>", html, StringComparison.Ordinal);
        Assert.Contains($"Created by {AppInfo.Current.Author}", html, StringComparison.Ordinal);
        Assert.Contains("id=\"about-dialog\"", html, StringComparison.Ordinal);
        Assert.Contains("<img src=\"/favicon.ico\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLiveHistoryPagesLikeTheLiveGridDoes()
    {
        // Enough history for more than one page: the history shows twenty a page, so twenty-five is
        // two pages and the pager has something to page through.
        var history = _fixture.Services.GetRequiredService<VideoLiveHistoryRepository>();
        var videos = _fixture.Services.GetRequiredService<VideoRepository>();
        long lastHistory = 0;
        for (var index = 0; index < 25; index++)
        {
            lastHistory = history.Insert(new VideoLiveHistoryEntity
            {
                FolderOfVideoToStream = "/clips",
                LocalDateTimeStartLive = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Local).AddMinutes(index),
                StreamUrl = "rtmp://ingest/live",
                StreamKey = "key",
                PlatformStreamName = "channel-history",
                UserName = "orbis"
            });

            videos.Insert(new VideoEntity
            {
                Name = $"clip-{index:00}",
                VideoPath = $"/clips/clip-{index:00}.mp4",
                Extension = "mp4",
                VideoLiveHistoryId = lastHistory,
                LiveStatus = LiveStatus.Ended,
                ShouldBeStop = false,
                StartDateLive = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Local).AddMinutes(index),
                ChannelName = "channel-history",
                VideoSettingId = 1
            });
        }

        using var page = await _fixture.Client.GetAsync("/orbis/mainLiveHistory");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();

        // The pager, in the same place and the same shape the live grid has it: a bar of its own at
        // the foot of the table, with the number of every page on it.
        Assert.Contains("pager-fixed", html, StringComparison.Ordinal);
        Assert.Contains("live-rows-container", html, StringComparison.Ordinal);
        Assert.Contains("<nav class=\"pager\"", html, StringComparison.Ordinal);

        // Both pages are offered, and the first is the one being shown.
        Assert.Contains(">1</a>", html, StringComparison.Ordinal);
        Assert.Contains(">2</a>", html, StringComparison.Ordinal);
        Assert.Contains("aria-current=\"page\"", html, StringComparison.Ordinal);

        // And the second page answers, so the numbers are links rather than decoration.
        // The history is newest first, so the twenty newest lives are on the first page and the
        // oldest five on the second: the numbers page through the history rather than repeat it.
        Assert.Contains("clip-24", html, StringComparison.Ordinal);
        Assert.Contains("clip-05", html, StringComparison.Ordinal);
        Assert.DoesNotContain("clip-00", html, StringComparison.Ordinal);

        using var second = await _fixture.Client.GetAsync("/orbis/mainLiveHistory?p=1");
        Assert.Equal(HttpStatusCode.OK, second.StatusCode);
        var secondHtml = await second.Content.ReadAsStringAsync();
        Assert.Contains("clip-00", secondHtml, StringComparison.Ordinal);
        Assert.DoesNotContain("clip-24", secondHtml, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheLiveHistory_LeavesTheImagesAndOtherOverlaysOut()
    {
        // A live is often built over overlays and images, and those rows land on the history as if
        // they were streams of their own: the grid lists lives, so only rows whose container is a
        // video are drawn, whatever filters (or their absence) the page came in with.
        var history = _fixture.Services.GetRequiredService<VideoLiveHistoryRepository>();
        var videos = _fixture.Services.GetRequiredService<VideoRepository>();

        var historyPkid = history.Insert(new VideoLiveHistoryEntity
        {
            FolderOfVideoToStream = "/clips",
            LocalDateTimeStartLive = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Local),
            StreamUrl = "rtmp://ingest/live",
            StreamKey = "key",
            PlatformStreamName = "channel-images",
            UserName = "orbis"
        });

        videos.Insert(new VideoEntity
        {
            Name = "real clip",
            VideoPath = "/clips/real-clip.mp4",
            Extension = "mp4",
            VideoLiveHistoryId = historyPkid,
            LiveStatus = LiveStatus.Ended,
            ShouldBeStop = false,
            StartDateLive = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Local),
            ChannelName = "channel-images",
            VideoSettingId = 1
        });

        var gif = new VideoEntity
        {
            Name = "animated overlay",
            VideoPath = "/clips/overlay.gif",
            Extension = "gif",
            VideoLiveHistoryId = historyPkid,
            LiveStatus = LiveStatus.Ended,
            ShouldBeStop = false,
            StartDateLive = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Local),
            ChannelName = "channel-images",
            VideoSettingId = 1
        };
        videos.Insert(gif);
        videos.Insert(new VideoEntity
        {
            Name = "static overlay",
            VideoPath = "/clips/overlay.PNG",
            Extension = "PNG",
            VideoLiveHistoryId = historyPkid,
            LiveStatus = LiveStatus.Ended,
            ShouldBeStop = false,
            StartDateLive = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Local),
            ChannelName = "channel-images",
            VideoSettingId = 1
        });

        // A container ffmpeg reads but the video settings do not offer is left out too: the
        // whitelist is the format select of the settings, not the wider set of ffmpeg containers.
        videos.Insert(new VideoEntity
        {
            Name = "off-list clip",
            VideoPath = "/clips/off-list.m2ts",
            Extension = "m2ts",
            VideoLiveHistoryId = historyPkid,
            LiveStatus = LiveStatus.Ended,
            ShouldBeStop = false,
            StartDateLive = new DateTime(2026, 2, 1, 10, 0, 0, DateTimeKind.Local),
            ChannelName = "channel-images",
            VideoSettingId = 1
        });

        // The fixture's database is shared by the tests of the class, so the page is narrowed with
        // the channel the rows were seeded under: only this test's rows can be on it, whatever lives
        // the tests before it streamed.
        using var page = await _fixture.Client.GetAsync("/orbis/mainLiveHistory?channelName=channel-images");
        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        var html = await page.Content.ReadAsStringAsync();

        Assert.Contains("real clip", html, StringComparison.Ordinal);
        Assert.DoesNotContain("animated overlay", html, StringComparison.Ordinal);
        Assert.DoesNotContain("static overlay", html, StringComparison.Ordinal);
        Assert.DoesNotContain("off-list clip", html, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("/orbis/mainMenu")]
    [InlineData("/orbis/mainLive")]
    [InlineData("/orbis/mainLive?liveStatus=LIVE&p=3")]
    [InlineData("/orbis/mainLive?handler=Rows")]
    [InlineData("/orbis/mainLive?link=1")]
    [InlineData("/orbis/mainLayout")]
    [InlineData("/orbis/mainLiveHistory")]
    [InlineData("/orbis/mainSetting")]
    [InlineData("/orbis/mainVideoSetting")]
    [InlineData("/orbis/mainVideoSetting?edit=new&preset=Twitch")]
    [InlineData("/orbis/mainChannelSetting")]
    [InlineData("/orbis/mainChannelSetting?edit=new&platform=twitch&active=true")]
    [InlineData("/orbis/mainTaskManager")]
    [InlineData("/orbis/mainTaskManager?handler=Stats")]
    [InlineData("/orbis/countdown")]
    public async Task Pages_RenderOnTheServer(string path)
    {
        // mainLive used to crash in the React build when no video was live (x?.map on a 404 body).
        using var response = await _fixture.Client.GetAsync(path);

        Assert.True(response.StatusCode == HttpStatusCode.OK, await response.Content.ReadAsStringAsync());
        Assert.Equal("text/html", response.Content.Headers.ContentType?.MediaType);
    }

    [Fact]
    public async Task LanguageSelector_StoresTheChoiceAndTranslatesThePages()
    {
        using var choose = new HttpRequestMessage(HttpMethod.Get, "/orbis/lang/it");
        choose.Headers.Referrer = new Uri(_fixture.Client.BaseAddress!, "/orbis/mainLive?p=1");
        using var chosen = await _fixture.NoRedirectClient.SendAsync(choose);

Assert.Equal(HttpStatusCode.Redirect, chosen.StatusCode);
        Assert.Equal("/orbis/mainLive?p=1", chosen.Headers.Location?.OriginalString);
        var cookie = chosen.Headers.GetValues("Set-Cookie").Single().Split(";")[0];

        using var page = new HttpRequestMessage(HttpMethod.Get, "/orbis/mainMenu");
        page.Headers.Add("Cookie", cookie);
        using var italian = await _fixture.NoRedirectClient.SendAsync(page);
        var html = await italian.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, italian.StatusCode);
        Assert.Contains("<html lang=\"it\"", html, StringComparison.Ordinal);
        Assert.Contains("Live", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheDashboardAsksForAWeaselWithABanner()
    {
        using var page = await _fixture.Client.GetAsync("/orbis/mainMenu");
        var html = await page.Content.ReadAsStringAsync();

        // The weasel is a banner across the foot of the dashboard, not a small button: the page
        // carries the banner itself and the words inside it.
        Assert.Contains("coffee-banner", html, StringComparison.Ordinal);
        Assert.Contains("https://buymeacoffee.com/zaccalos", html, StringComparison.Ordinal);

        // The words inside it are translated like the rest of the page, and in the language the page
        // is being served in rather than the one it was written in.
        Assert.Contains("Pay me a weasel", html, StringComparison.Ordinal);

        // It goes out to the coffee page in a new tab, and the tab it leaves behind must not be able
        // to reach the window it opened.
        Assert.Contains("rel=\"noopener noreferrer\"", html, StringComparison.Ordinal);
    }

    [Fact]
    public async Task LanguageSelector_NeverRedirectsOutsideTheApplication()
    {
        using var choose = new HttpRequestMessage(HttpMethod.Get, "/orbis/lang/xx");
        choose.Headers.Referrer = new Uri("http://evil.example//orbis/x");
        using var response = await _fixture.NoRedirectClient.SendAsync(choose);

        Assert.Equal("/orbis/mainMenu", response.Headers.Location?.OriginalString);
        Assert.False(response.Headers.Contains("Set-Cookie"));
    }

    [Fact]
    public async Task UnknownPaths_AreNotFound()
    {
        using var response = await _fixture.Client.GetAsync("/orbis/liveSettings");

        Assert.Equal(HttpStatusCode.NotFound, response.StatusCode);
    }

    [Fact]
    public async Task Swagger_IsExposedUnderTheDocumentedPaths()
    {
        using var document = await _fixture.Client.GetAsync("/documentazione");
        Assert.Equal(HttpStatusCode.OK, document.StatusCode);
        Assert.Equal("application/json", document.Content.Headers.ContentType?.MediaType);

        var json = await document.Content.ReadFromJsonAsync<JsonDocument>();
        Assert.NotNull(json);
        Assert.StartsWith("3.0", json!.RootElement.GetProperty("openapi").GetString()!, StringComparison.Ordinal);
        Assert.True(json.RootElement.TryGetProperty("paths", out var paths));
        Assert.True(paths.TryGetProperty("/live/start-live", out _));

        using var redirect = await _fixture.NoRedirectClient.GetAsync(
            "/swagger-ui.html",
            HttpCompletionOption.ResponseHeadersRead);
        Assert.Equal(HttpStatusCode.Redirect, redirect.StatusCode);
        Assert.Equal("/swagger-ui/index.html", redirect.Headers.Location?.OriginalString);
    }

    [Fact]
    public async Task GetPage_ReturnsTheSpringPageEnvelope()
    {
        using var response = await _fixture.Client.GetAsync("/video/getPage?size=5&page=0&sort=pkid,desc");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var page = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Array, page.GetProperty("content").ValueKind);
        var metadata = page.GetProperty("page");
        var total = metadata.GetProperty("totalElements").GetInt64();
        Assert.Equal(5, metadata.GetProperty("size").GetInt32());
        Assert.Equal(0, metadata.GetProperty("number").GetInt32());
        Assert.True(total >= 0);
        Assert.Equal(total == 0, metadata.GetProperty("empty").GetBoolean());
        Assert.True(metadata.GetProperty("first").GetBoolean());
        Assert.Equal(page.GetProperty("content").GetArrayLength(), metadata.GetProperty("numberOfElements").GetInt32());
        Assert.Equal(
            total == 0 ? 0 : (int)Math.Ceiling(total / 5d),
            metadata.GetProperty("totalPages").GetInt32());
        Assert.Equal("DESC", metadata.GetProperty("sort").GetProperty("sort")[0].GetProperty("direction").GetString());
    }

    [Fact]
    public async Task GetAllVideo_RejectsAnUnknownFilterProperty()
    {
        using var response = await _fixture.Client.GetAsync("/video/getAllVideo?thisIsNotAColumn=1");

        Assert.Equal(HttpStatusCode.InternalServerError, response.StatusCode);
    }

    [Fact]
    public async Task GetAllVideo_IgnoresThePagingSortAndLanguageParameters()
    {
        using var response = await _fixture.Client.GetAsync(
            "/video/getAllVideo?size=2&page=0&sort=startDateLive,desc&lang=it&platform=Twitch");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Fact]
    public async Task Settings_AreCreatedListedAndDeleted()
    {
        var payload = new
        {
            streamUrl = "rtmp://ingest.example/live",
            streamKey = "stream-key",
            platformStreamName = "channel-e2e",
            description = "created by the test suite",
            isActive = true,
            channelName = "channel-e2e",
            videoFolder = _fixture.DataDirectory
        };

        using var invalid = await _fixture.Client.PostAsJsonAsync("/settings/save", new { streamUrl = "rtmp://x" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);
        // The Java ExceptionsHandler answered the Bean Validation failures with a plain
        // field -> localized message map.
        var validation = await invalid.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(validation.GetProperty("streamKey").GetString()!.Length > 0);
        Assert.True(validation.GetProperty("channelName").GetString()!.Length > 0);

        using var created = await _fixture.Client.PostAsJsonAsync("/settings/save", payload);
        Assert.Equal(HttpStatusCode.Created, created.StatusCode);
        var createdBody = await created.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("success", createdBody.GetProperty("response").GetString());

        using var duplicated = await _fixture.Client.PostAsJsonAsync("/settings/save", payload);
        Assert.Equal(HttpStatusCode.Conflict, duplicated.StatusCode);

        using var list = await _fixture.Client.GetAsync("/settings/retrive?channelName=channel-e2e");
        var settings = await list.Content.ReadFromJsonAsync<JsonElement>();
        var saved = Assert.Single(settings.EnumerateArray());
        Assert.Equal("rtmp://ingest.example/live", saved.GetProperty("streamUrl").GetString());
        var id = saved.GetProperty("id").GetInt32();

        using var changed = await _fixture.Client.PutAsJsonAsync(
            $"/settings/change?id={id}",
            payload with { description = "updated" });
        // modifySetting answered HttpStatus.ACCEPTED in the Java controller.
        Assert.Equal(HttpStatusCode.Accepted, changed.StatusCode);

        using var reloaded = await _fixture.Client.GetAsync("/settings/retrive?channelName=channel-e2e");
        var updated = Assert.Single((await reloaded.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray());
        Assert.Equal("updated", updated.GetProperty("description").GetString());

        using var deleted = await _fixture.Client.DeleteAsync($"/settings/delete?id={id}");
        Assert.Equal(HttpStatusCode.OK, deleted.StatusCode);

        using var afterDelete = await _fixture.Client.GetAsync("/settings/retrive?channelName=channel-e2e");
        var remaining = await afterDelete.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Empty(remaining.EnumerateArray());
    }

    [Fact]
    public async Task StartLive_ValidatesTheRequestAndRecordsTheFailureOfTheStreamer()
    {
        using var invalid = await _fixture.Client.PostAsJsonAsync("/live/start-live", new { streamUrl = "rtmp://x" });
        Assert.Equal(HttpStatusCode.BadRequest, invalid.StatusCode);

        var emptyFolder = Path.Combine(_fixture.DataDirectory, "empty-folder");
        Directory.CreateDirectory(emptyFolder);
        using var noVideos = await _fixture.Client.PostAsJsonAsync("/live/start-live", new
        {
            streamUrl = "rtmp://ingest.example/live",
            streamKey = "stream-key",
            videoPath = emptyFolder,
            platformStreamName = "channel-e2e-empty",
            channelName = "channel-e2e-empty"
        });
        Assert.Equal(HttpStatusCode.NotFound, noVideos.StatusCode);

        using var missing = await _fixture.Client.PostAsJsonAsync("/live/start-live", new
        {
            streamUrl = "rtmp://ingest.example/live",
            streamKey = "stream-key",
            videoPath = $"\"{Path.Combine(_fixture.DataDirectory, "missing clip.mp4")}\"",
            platformStreamName = "channel-e2e-missing",
            channelName = "channel-e2e-missing"
        });
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);

        var folder = Path.Combine(_fixture.DataDirectory, "clips");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "clip.mp4"), [0x00, 0x01, 0x02]);

        using var started = await _fixture.Client.PostAsJsonAsync("/live/start-live", new
        {
            streamUrl = "rtmp://ingest.example/live",
            streamKey = "stream-key",
            videoPath = folder,
            platformStreamName = "channel-e2e-live",
            channelName = "channel-e2e-live",
            videoSettingsRecord = new
            {
                id = TwitchVideoSettingId,
                title = "Default Twitch",
                isDefaultConfiguration = true,
                defaultPlatformConfiguration = "Twitch",
                videoCodec = 27,
                videoCodecName = "libx264",
                pixelFormat = 0,
                videoBitrate = 5_000_000,
                videoFormat = "flv",
                gopSize = 2,
                isVideoAndAudioSettingActive = true,
                audioSettingRecord = new { audioCodec = 86018, audioBitrate = 128_000 }
            }
        });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);

        // ffmpeg is not installed in the test environment: the row must exist and the failure must
        // be reported through the video status/message instead of an HTTP error.
        VideoSnapshot? video = null;
        for (var attempt = 0; attempt < 40 && video is null; attempt++)
        {
            using var list = await _fixture.Client.GetAsync("/video/getPage?size=50&sort=pkid,desc");
            var page = await list.Content.ReadFromJsonAsync<JsonElement>();
            video = page.GetProperty("content").EnumerateArray()
                .Select(item => new VideoSnapshot(
                    item.GetProperty("pkid").GetInt32(),
                    item.GetProperty("name").GetString() ?? string.Empty,
                    item.GetProperty("liveStatus").GetString() ?? string.Empty,
                    item.GetProperty("message").GetString()))
                .FirstOrDefault(item => item.Name == "clip.mp4");

            if (video is null)
            {
                await Task.Delay(250);
            }
        }

        Assert.NotNull(video);
        var deadline = DateTime.UtcNow.AddSeconds(20);
        while (video!.Status != "ERROR" && video.Status != "ENDED" && DateTime.UtcNow < deadline)
        {
            await Task.Delay(250);
            using var list = await _fixture.Client.GetAsync("/video/getPage?size=50&sort=pkid,desc");
            var page = await list.Content.ReadFromJsonAsync<JsonElement>();
            var current = page.GetProperty("content").EnumerateArray()
                .Select(item => new VideoSnapshot(
                    item.GetProperty("pkid").GetInt32(),
                    item.GetProperty("name").GetString() ?? string.Empty,
                    item.GetProperty("liveStatus").GetString() ?? string.Empty,
                    item.GetProperty("message").GetString()))
                .First(item => item.Pkid == video.Pkid);
            video = current;
        }

        Assert.True(video!.Status == "ERROR" || video.Status == "ENDED");
        Assert.Equal("mp4", await ExtensionOf(video.Pkid));
        await AssertRelationsOf(video.Pkid);

        using var stopped = await _fixture.Client.PutAsync($"/live/stop-live?videoLivePkid={video.Pkid}", null);
        Assert.Equal(HttpStatusCode.OK, stopped.StatusCode);

        // unlockVideo answered HttpStatus.ACCEPTED: the unlock runs in the task executor.
        using var lockResponse = await _fixture.Client.PutAsync($"/video/unlockVideo?videoKey={video.Pkid}", null);
        Assert.Equal(HttpStatusCode.Accepted, lockResponse.StatusCode);
    }

    [Fact]
    public async Task MainLive_RowFormsCarryTheVideoKeyInTheirAction()
    {
        // asp-all-route-data replaces the whole route value dictionary, so the asp-route-pkid of the
        // sibling attribute was silently dropped and Stop/Replay/Unlock ran with pkid = 0, which the
        // services reported as "Video non trovato".
        var folder = Path.Combine(_fixture.DataDirectory, "row-forms");
        Directory.CreateDirectory(folder);
        await File.WriteAllBytesAsync(Path.Combine(folder, "row.mp4"), [0x00, 0x01, 0x02]);

        using var started = await _fixture.Client.PostAsJsonAsync("/live/start-live", new
        {
            streamUrl = "rtmp://ingest.example/live",
            streamKey = "stream-key",
            videoPath = folder,
            platformStreamName = "channel-e2e-row",
            channelName = "channel-e2e-row",
            videoSettingsRecord = new
            {
                id = TwitchVideoSettingId,
                title = "Default Twitch",
                isDefaultConfiguration = true,
                defaultPlatformConfiguration = "Twitch",
                videoCodec = 27,
                videoCodecName = "libx264",
                pixelFormat = 0,
                videoBitrate = 5_000_000,
                videoFormat = "flv",
                gopSize = 2,
                isVideoAndAudioSettingActive = true,
                audioSettingRecord = new { audioCodec = 86018, audioBitrate = 128_000 }
            }
        });
        Assert.Equal(HttpStatusCode.Accepted, started.StatusCode);

        var pkid = 0;
        for (var attempt = 0; attempt < 40 && pkid == 0; attempt++)
        {
            using var list = await _fixture.Client.GetAsync("/video/getPage?size=200&sort=pkid,desc");
            var page = await list.Content.ReadFromJsonAsync<JsonElement>();
            pkid = page.GetProperty("content").EnumerateArray()
                .Where(item => item.GetProperty("name").GetString() == "row.mp4")
                .Select(item => item.GetProperty("pkid").GetInt32())
                .FirstOrDefault();
            if (pkid == 0)
            {
                await Task.Delay(250);
            }
        }

        Assert.NotEqual(0, pkid);

        using var html = await _fixture.Client.GetAsync("/orbis/mainLive?channelName=channel-e2e-row");
        var body = await html.Content.ReadAsStringAsync();

        var actions = Regex.Matches(body, "<form[^>]*>")
            .Select(match => match.Value)
            .Where(form => form.Contains("action=\"", StringComparison.Ordinal))
            .Where(form => form.Contains("handler=Stop", StringComparison.Ordinal)
                || form.Contains("handler=Replay", StringComparison.Ordinal)
                || form.Contains("handler=Unlock", StringComparison.Ordinal))
            .Select(form => form[form.IndexOf("action=\"", StringComparison.Ordinal)..])
            // The page carries the ampersands of the query string escaped: they are the separators
            // this test looks for, so the address is read as the browser will send it.
            .Select(form => WebUtility.HtmlDecode(form))
            .ToList();

        var rowForms = actions.Where(action => !action.Contains("handler=Unlock", StringComparison.Ordinal)).ToList();
        Assert.NotEmpty(rowForms);
        Assert.All(rowForms, action => Assert.Matches(@"[?&]pkid=\d+", action));
        Assert.Contains(rowForms, action => action.Contains($"pkid={pkid}", StringComparison.Ordinal));

        var unlockForms = actions.Where(action => action.Contains("handler=Unlock", StringComparison.Ordinal)).ToList();
        Assert.All(unlockForms, action => Assert.Matches(@"[?&]videoKey=\d+", action));

        // The row says it is working: a spinner sits with the icons that start, stop and restart, and
        // it only shows once the form is really on its way, not while the question is being asked.
        Assert.Contains("data-row", body, StringComparison.Ordinal);
        Assert.Contains("data-while=\"busy\"", body, StringComparison.Ordinal);
        Assert.Contains("class=\"spinner\"", body, StringComparison.Ordinal);

        // The rows are redone when the server says one moved, from the change they were drawn from,
        // and never on a timer.
        Assert.Matches("data-refresh=\"[^\"]*handler=Rows[^\"]*\" data-since=\"\\d+\"", body);
        Assert.DoesNotContain("data-interval", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task MainLive_StartLiveOpensWithUrlParameter()
    {
        // Without the shortcut the wizard is closed, and it is not the script that opens it: a page
        // that arrives with the link already shows it.
        using var plain = await _fixture.Client.GetAsync("/orbis/mainLive");
        var plainBody = await plain.Content.ReadAsStringAsync();
        // Razor writes a data-* attribute even when its value is null: closed has to be said ("0"),
        // or every dialog of the page opened on arrival.
        Assert.Contains("id=\"start-dialog\" data-open=\"0\"", plainBody, StringComparison.Ordinal);
        Assert.Contains("id=\"playlist-dialog\" data-busy-host data-open=\"0\"", plainBody, StringComparison.Ordinal);

        using var asked = await _fixture.Client.GetAsync("/orbis/mainLive?start=1");
        var askedBody = await asked.Content.ReadAsStringAsync();
        Assert.Contains("id=\"start-dialog\" data-open=\"\"", askedBody, StringComparison.Ordinal);

        // The playlist wizard is opened the same way, by its own parameter.
        using var playlistAsked = await _fixture.Client.GetAsync("/orbis/mainLive?playlist=1");
        var playlistBody = await playlistAsked.Content.ReadAsStringAsync();
        Assert.Contains("id=\"playlist-dialog\" data-busy-host data-open=\"\"", playlistBody, StringComparison.Ordinal);

        // The first step leads to the canvas, which is closed and has not listed any source yet:
        // the composer only boots when its dialog opens.
        Assert.Contains("data-wizard-next=\"compose-dialog\"", plainBody, StringComparison.Ordinal);
        Assert.Contains("id=\"compose-dialog\" data-busy-host data-open=\"0\"", plainBody, StringComparison.Ordinal);
        Assert.Contains("data-composer-start-form", plainBody, StringComparison.Ordinal);

        // The setting is chosen on a step of its own, and the channel on the next one: only the first
        // is on screen, and the button on the footer is the one that goes with the step on screen.
        Assert.Contains("data-wizard-panel=\"1\"", plainBody, StringComparison.Ordinal);
        Assert.Contains("data-wizard-panel=\"2\" hidden", plainBody, StringComparison.Ordinal);
        Assert.Contains("data-wizard-show=\"1\" data-wizard-go=\"2\"", plainBody, StringComparison.Ordinal);
        Assert.Contains("data-wizard-show=\"2\" data-wizard-go=\"1\" hidden", plainBody, StringComparison.Ordinal);

        // A refused start comes back on the canvas, with the scene and the two picks it was sent with.
        using var refused = await _fixture.Client.GetAsync("/orbis/mainLive?compose=7&settingId=3&configurationId=4");
        var refusedBody = await refused.Content.ReadAsStringAsync();
        Assert.Contains("id=\"compose-dialog\" data-busy-host data-open=\"\"", refusedBody, StringComparison.Ordinal);
        Assert.Contains("data-scene=\"7\"", refusedBody, StringComparison.Ordinal);
        Assert.Contains("name=\"settingId\" value=\"3\"", refusedBody, StringComparison.Ordinal);

        // Starting a live starts ffmpeg on the server: the dialog says so instead of looking inert.
        Assert.Contains("data-while=\"busy\"", plainBody, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskManager_ShowsTheMetersStraightAwayAndTheFactsOnTheirOwn()
    {
        using var page = await _fixture.Client.GetAsync("/orbis/mainTaskManager");
        var body = await page.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        // The meters of the Java build: the test host answers in English. They are the cheap
        // part of the page, so they are in the first answer. The processor has a card of its own
        // and the card another: which of the two the machine answers decides which of them stays.
        Assert.Contains("ring", body, StringComparison.Ordinal);
        Assert.Contains("CPU TEMPERATURE", body, StringComparison.Ordinal);
        Assert.Contains("GPU TEMPERATURE", body, StringComparison.Ordinal);
        Assert.Contains("SWAP", body, StringComparison.Ordinal);

        // What the machine is needs WMI, which is why the panel is asked for on its own: the page
        // says where it will come from, shows a loading only if the answer is late, and does not
        // wait for it to open.
        Assert.Contains("data-load=\"/orbis/mainTaskManager?handler=Facts\"", body, StringComparison.Ordinal);
        Assert.Contains("data-while=\"loading\"", body, StringComparison.Ordinal);
        Assert.DoesNotContain(Environment.MachineName, body, StringComparison.Ordinal);

        using var facts = await _fixture.Client.GetAsync("/orbis/mainTaskManager?handler=Facts");
        var panel = await facts.Content.ReadAsStringAsync();

        Assert.Equal(HttpStatusCode.OK, facts.StatusCode);

        // The panel itself: the labels come from the bundle and the values from the machine, so at
        // least the machine name and the runtime are always there.
        Assert.Contains("class=\"facts\"", panel, StringComparison.Ordinal);
        Assert.Contains(Environment.MachineName, panel, StringComparison.Ordinal);
        Assert.Contains(".NET", panel, StringComparison.Ordinal);

        // And it is the only thing in it: no meter travels with the panel.
        Assert.DoesNotContain("ring", panel, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TaskManager_PushesTheMetersInsteadOfBeingAskedForThem()
    {
        // The page is painted by the push channel: it carries the region the values arrive into and
        // the name of each meter, so the script can fill them without asking the server again.
        using var page = await _fixture.Client.GetAsync("/orbis/mainTaskManager");
        var body = await page.Content.ReadAsStringAsync();

        Assert.Contains("data-stats", body, StringComparison.Ordinal);
        Assert.DoesNotContain("data-interval", body, StringComparison.Ordinal);
        Assert.DoesNotContain("handler=Stats", body, StringComparison.Ordinal);

        foreach (var key in new[] { "cpu", "ram", "swap", "cpu_temperature", "gpu_temperature" })
        {
            Assert.Contains($"data-key=\"{key}\"", body, StringComparison.Ordinal);
        }

        // Nothing is measured before the page goes out: the meters start in their loading and the
        // first sample of the channel ends it.
        Assert.Contains("data-stats data-state=\"loading\"", body, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Updates_SaysWhenARowMovedAndOnlyWhenSomeoneIsListening()
    {
        // The channel of the changes: it answers the counters at once, and a rows message only
        // after something really moved. The answer never ends, so it is read as it comes.
        using var request = new HttpRequestMessage(HttpMethod.Get, "/updates?watch=stats");
        using var page = await _fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await page.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);
        Assert.Equal("text/event-stream", page.Content.Headers.ContentType?.MediaType);

        Assert.Equal("retry: 2000", await reader.ReadLineAsync());
        Assert.Equal(string.Empty, await reader.ReadLineAsync());

        // A counter is not a change, so it carries no id: the browser keeps the last change number
        // and resumes the stream from there.
        Assert.Equal("event: stats", await reader.ReadLineAsync());

        var line = await reader.ReadLineAsync() ?? string.Empty;
        Assert.StartsWith("data: {", line, StringComparison.Ordinal);

        // Under the names the cards carry, not the API ones ("CPU", "TEMPERATURA CPU"): a name that
        // does not match leaves the meter on its dash forever, with nothing to say it is wrong.
        using var values = System.Text.Json.JsonDocument.Parse(line["data: ".Length..]);
        foreach (var key in new[] { "cpu", "ram", "swap", "cpu_temperature", "gpu_temperature", "app_cpu", "app_gpu", "app_disk", "app_network" })
        {
            Assert.True(values.RootElement.TryGetProperty(key, out _), $"missing {key} in {line}");
        }

        Assert.Equal(string.Empty, await reader.ReadLineAsync());

        // A window that asked for nothing is not left with a connection open doing nothing.
        using var silent = await _fixture.Client.GetAsync("/updates");
        Assert.Equal("", await silent.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task Updates_SendsRowsOnlyWhenARowReallyMoved()
    {
        var notifier = _fixture.Services.GetRequiredService<LiveChangeNotifier>();

        // From the change the page was drawn from: nothing to say until something moves.
        using var request = new HttpRequestMessage(HttpMethod.Get, $"/updates?watch=rows&since={notifier.Version}");
        using var page = await _fixture.Client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead);
        using var reader = new StreamReader(await page.Content.ReadAsStreamAsync());

        Assert.Equal(HttpStatusCode.OK, page.StatusCode);

        using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(20));

        // The hello says how long to wait after a dropped stream, and it is what makes the browser
        // see the stream as open before there is anything to say.
        Assert.Equal("retry: 2000", await reader.ReadLineAsync(cancel.Token));
        Assert.Equal(string.Empty, await reader.ReadLineAsync(cancel.Token));

        var reading = reader.ReadLineAsync(cancel.Token);

        // The rows are asked again only when a live row changed, and the number that comes with the
        // message is the change the page must resume from after a reconnect.
        notifier.Raise();
        Assert.Equal($"id: {notifier.Version}", await reading);

        Assert.Equal("event: rows", await reader.ReadLineAsync(cancel.Token));
        Assert.Equal($"data: {notifier.Version}", await reader.ReadLineAsync(cancel.Token));
        Assert.Equal(string.Empty, await reader.ReadLineAsync(cancel.Token));

        // A page that asks from a change older than the last one is told at once, instead of waiting
        // for a change that may not come: that is the reconnect of a page whose stream was closed.
        using var ask = new HttpRequestMessage(HttpMethod.Get, $"/updates?watch=rows&since={Math.Max(0, notifier.Version - 1)}");
        using var resumed = await _fixture.Client.SendAsync(ask, HttpCompletionOption.ResponseHeadersRead);
        using var resumedReader = new StreamReader(await resumed.Content.ReadAsStreamAsync());

        Assert.Equal("retry: 2000", await resumedReader.ReadLineAsync(cancel.Token));
        Assert.Equal(string.Empty, await resumedReader.ReadLineAsync(cancel.Token));
        Assert.Equal($"id: {notifier.Version}", await resumedReader.ReadLineAsync(cancel.Token));
        Assert.Equal("event: rows", await resumedReader.ReadLineAsync(cancel.Token));
    }

    /// <summary>The live page needs the platform (history) and the setting of every video.</summary>
    private async Task AssertRelationsOf(int videoKey)
    {
        using var list = await _fixture.Client.GetAsync("/video/getAllVideo?size=200&sort=pkid,desc");
        var item = (await list.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("content").EnumerateArray()
            .First(candidate => candidate.GetProperty("pkid").GetInt32() == videoKey);

        Assert.Equal("channel-e2e-live", item.GetProperty("videoLiveHistory").GetProperty("platformStreamName").GetString());
        Assert.Equal("libx264", item.GetProperty("videoSetting").GetProperty("videoCodecName").GetString());
    }

    private async Task<string?> ExtensionOf(int videoKey)
    {
        using var list = await _fixture.Client.GetAsync($"/video/getAllVideo?size=200&sort=pkid,desc");
        var page = await list.Content.ReadFromJsonAsync<JsonElement>();
        return page.GetProperty("content").EnumerateArray()
            .First(item => item.GetProperty("pkid").GetInt32() == videoKey)
            .GetProperty("extension")
            .GetString();
    }

    [Fact]
    public async Task VideoSettings_ExposeTheDefaultPlatformConfigurations()
    {
        using var response = await _fixture.Client.GetAsync("/video-setting/getVideoSettings");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var settings = await response.Content.ReadFromJsonAsync<JsonElement>();
        var platforms = settings.EnumerateArray()
            .Select(item => item.GetProperty("defaultPlatformConfiguration").GetString())
            .ToHashSet(StringComparer.Ordinal);

        Assert.Contains("Twitch", platforms);
        Assert.Contains("Youtube", platforms);
    }

    [Fact]
    public async Task SystemInformation_IsServedAsPlainNumbers()
    {
        foreach (var endpoint in new[] { "/cpu", "/ram", "/swap" })
        {
            using var response = await _fixture.Client.GetAsync($"/taskManager/statistics{endpoint}");
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);

            var value = await response.Content.ReadFromJsonAsync<JsonElement>();
            Assert.Equal(JsonValueKind.Number, value.ValueKind);
            Assert.InRange(value.GetDouble(), 0d, 100d);
        }

        using var all = await _fixture.Client.GetAsync("/taskManager/statistics/allInfo");
        Assert.Equal(HttpStatusCode.OK, all.StatusCode);
        var fields = (await all.Content.ReadFromJsonAsync<JsonElement>()).EnumerateArray()
            .Select(item => item.GetProperty("field").GetString())
            .ToHashSet(StringComparer.Ordinal);
        Assert.Contains("CPU", fields);
        Assert.Contains("RAM", fields);
        Assert.Contains("TEMPERATURA CPU", fields);
        Assert.Contains("TEMPERATURA GPU", fields);
        Assert.Contains("APP CPU", fields);
        Assert.Contains("APP GPU", fields);
        Assert.Contains("APP DISK", fields);
        Assert.Contains("APP NETWORK", fields);
    }

    [Theory]
    [InlineData("/cpu/temperature")]
    [InlineData("/gpu/temperature")]
    public async Task Temperatures_AreServedAsPlainNumbersOrAsNothingAtAll(string endpoint)
    {
        // A machine with no sensor for a temperature answers -1 rather than a made up number: the
        // meter reads that as the reason to leave the page instead of showing a dash forever.
        using var response = await _fixture.Client.GetAsync($"/taskManager/statistics{endpoint}");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);

        var value = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Number, value.ValueKind);
        var celsius = value.GetDouble();
        Assert.True(celsius == SystemInfoProviderFactory.NotAvailable || celsius is >= 1 and <= 120, $"{endpoint} answered {celsius}");
    }

    [Fact]
    public async Task LanguageQueryParameterIsNotAFilter()
    {
        using var response = await _fixture.Client.GetAsync("/settings/retrive?lang=it");

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    private sealed record VideoSnapshot(int Pkid, string Name, string Status, string? Message);
}
