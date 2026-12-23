using Orbis.Stream.Core.Contracts;
using Orbis.Stream.Core.Domain;
using Orbis.Stream.Core.I18n;
using Orbis.Stream.Core.Streaming;

namespace Orbis.Stream.Core.Pages;

/// <summary>Pager of the lists: a window of five pages around the current one, as the React tables had.</summary>
public sealed record PagerModel(int Current, int Total, Func<int, string> Href)
{
    public IEnumerable<int> Window
    {
        get
        {
            var first = Math.Clamp(Current - 2, 0, Math.Max(Total - 5, 0));
            return Enumerable.Range(first, Math.Min(5, Total));
        }
    }
}

/// <summary>
/// The scene composer: the scene it opens on, if any (after a refused start), and what it edits.
/// A <see cref="Layout"/> composer draws the empty slots of a layout and saves them for later; the
/// one of the live wizard fills the slots of a layout with sources and starts the live from them;
/// <see cref="Record"/> composes the same scene to record it locally to disk.
/// </summary>
public sealed record SceneComposerModel(long? Scene, bool Layout = false, bool Record = false);

public static class LiveStatusView
{
    public static string Key(LiveStatus? status) => status switch
    {
        LiveStatus.Live => "liveStatusLive",
        LiveStatus.Connecting => "liveStatusConnecting",
        LiveStatus.Reconnecting => "liveStatusReconnecting",
        LiveStatus.Ended => "liveStatusEnded",
        LiveStatus.Error => "liveStatusError",
        LiveStatus.Stopped => "liveStatusStopped",
        _ => "liveStatusOffline"
    };

    public static string Css(LiveStatus? status) => status switch
    {
        LiveStatus.Live => "live",
        LiveStatus.Connecting => "connecting",
        LiveStatus.Reconnecting => "connecting",
        LiveStatus.Ended => "ended",
        LiveStatus.Error => "error",
        LiveStatus.Stopped => "stopped",
        _ => string.Empty
    };

    public static string Date(DateTime? value, string format) =>
        value?.ToString(format, System.Globalization.CultureInfo.InvariantCulture) ?? "N/A";
}

/// <summary>The name a video setting is shown under, in the wizard and in the settings.</summary>
public static class SettingTitleView
{
    /// <summary>
    /// The name it was given; for the low CPU defaults this application seeds, the one of the
    /// language of the page. The seeds spell some platforms the way they were stored ("Default Low
    /// Youtube"), so the match ignores case, and the key is the name of the platform without its
    /// spaces ("Facebook Gaming" is <c>defaultLowFacebookGaming</c>).
    /// </summary>
    public static string Of(string? title, UiText text)
    {
        ArgumentNullException.ThrowIfNull(text);

        if (string.IsNullOrWhiteSpace(title))
        {
            return text["untitled"];
        }

        foreach (var platform in MainChannelSettingModel.Platforms)
        {
            if (string.Equals(title.Trim(), "Default Low " + platform.Label, StringComparison.OrdinalIgnoreCase))
            {
                return text["defaultLow" + platform.Label.Replace(" ", string.Empty, StringComparison.Ordinal)];
            }
        }

        return title;
    }
}

/// <summary>
/// What a streaming configuration has to say about its stream key to a platform that expires them
/// (Facebook, see <see cref="Streaming.ExpiringStreamKeys"/>): whether the key it keeps can still
/// be streamed with, and since when. Shown wherever the key is asked for or edited, because the
/// key is not something the user can tell is stale - the page is the only thing that knows how long
/// ago it was written.
/// </summary>
public sealed record StreamKeyAge(string? PlatformStreamName, string? StreamUrl, DateTime? SavedAt)
{
    /// <summary>Whether the stored key is past its life. False for a platform whose keys do not expire.</summary>
    public bool Expired => ExpiringStreamKeys.IsExpired(PlatformStreamName, StreamUrl, SavedAt, DateTime.Now);

    /// <summary>The key was saved, and it is still good: when, so the user can see how much is left of it.</summary>
    public bool Saved => !Expired && SavedAt is not null;

    public static StreamKeyAge Of(SettingResponse configuration)
    {
        ArgumentNullException.ThrowIfNull(configuration);

        return new StreamKeyAge(configuration.PlatformStreamName, configuration.StreamUrl, configuration.StreamKeySavedAt);
    }
}

/// <summary>
/// Public page of a live on its platform, built from the RTMP ingest stored with the live: the
/// ingest URL is the only platform evidence a video row carries, so a configuration that points
/// to a custom ingest (a service this application does not know) has no link.
/// </summary>
public static class LiveLinkView
{
    /// <summary>
    /// Where a Facebook live is stood up and where its stream key is read. The address the producer
    /// opens on its own, without a version segment: the one the dashboard and the help pages of
    /// Meta link to, and the only one that keeps working when the version behind it changes.
    /// </summary>
    public const string FacebookProducerUrl = "https://www.facebook.com/live/producer";
    /// <summary>Platform of an ingest URL (<c>twitch</c>, <c>youtube</c>, <c>kick</c>, <c>facebook</c>, <c>tiktok</c>), or null if unknown.</summary>
    public static string? PlatformOf(string? streamUrl)
    {
        if (string.IsNullOrWhiteSpace(streamUrl))
        {
            return null;
        }

        // A configuration saved with the RTMPS url of before still points at YouTube: it is compared
        // the way it is streamed, with the host the stream is sent to. The slash at the end is the
        // one the dashboards write and the presets do not: it is the same ingest either way.
        var normalized = StreamPlatforms.NormalizeIngestUrl(streamUrl).Trim().TrimEnd('/');
        var platform = MainChannelSettingModel.Platforms
            .FirstOrDefault(known => string.Equals(known.StreamUrl, normalized, StringComparison.OrdinalIgnoreCase));
        if (platform is not null)
        {
            return platform.Value;
        }

        // An ingest of the account or of the live is not always the preset (a Kick endpoint of its
        // own, a Facebook host of the broadcast, a TikTok server of another region): those platforms are recognised by their domain.
        var detected = StreamPlatforms.Detect(normalized);
        return MainChannelSettingModel.Platforms
            .FirstOrDefault(known => known.PersonalIngest && known.Platform == detected)?.Value;
    }

    /// <summary>
    /// The platform mark, as the outline of an SVG so it is drawn in the colour of the page rather
    /// than as a glyph of an icon font: the marks of the platforms are brands of their own and the
    /// Segoe glyphs they were drawn with were none of them.
    /// </summary>
    public static string MarkupOf(string? platform) => platform switch
    {
        "twitch" => TwitchMark,
        "youtube" => YoutubeMark,
        "kick" => KickMark,
        "facebook" => FacebookGamingMark,
        "tiktok" => TikTokMark,
        _ => PlayMark
    };

    /// <summary>The class that colours the mark of a platform.</summary>
    public static string ClassOf(string? platform) => platform switch
    {
        "twitch" => "platform-twitch",
        "youtube" => "platform-youtube",
        "kick" => "platform-kick",
        "facebook" => "platform-facebook",
        "tiktok" => "platform-tiktok",
        _ => "platform-generic"
    };

    /// <summary>The Twitch mark.</summary>
    private const string TwitchMark =
        "M11.571 4.714h1.715v5.143H11.57zm4.715 0H18v5.143h-1.714zM6 0L1.714 4.286v15.428h5.143V24l4.286-4.286h3.428L22.286 12V0zm14.571 11.143l-3.428 3.428h-3.429l-3 3v-3H6.857V1.714h13.714Z";

    /// <summary>The YouTube mark.</summary>
    private const string YoutubeMark =
        "M23.498 6.186a3.016 3.016 0 0 0-2.122-2.136C19.505 3.545 12 3.545 12 3.545s-7.505 0-9.377.505A3.017 3.017 0 0 0 .502 6.186C0 8.07 0 12 0 12s0 3.93.502 5.814a3.016 3.016 0 0 0 2.122 2.136c1.871.505 9.376.505 9.376.505s7.505 0 9.377-.505a3.015 3.015 0 0 0 2.122-2.136C24 15.93 24 12 24 12s0-3.93-.502-5.814zM9.545 15.568V8.432L15.818 12l-6.273 3.568z";

    /// <summary>The Kick mark.</summary>
    private const string KickMark =
        "M1.333 0h8v5.333H12V2.667h2.667V0h8v8H20v2.667h-2.667v2.666H20V16h2.667v8h-8v-2.667H12v-2.666H9.333V24h-8Z";

    /// <summary>
    /// The Facebook Gaming logo as Meta draws it: the blue square with the two pieces of the mark
    /// cut out of it, on the proportions of the official artwork. The pieces are holes (they wind
    /// the other way round from the square), so the mark is one path in one colour like the
    /// others, and whatever is behind it shows through them - white, where the page draws the logo.
    /// </summary>
    private const string FacebookGamingMark = "M0 0h24v24H0zM3.75 3.75v16.5h10.8v-5.03H8.83V8.82h11.48V3.75zM9.5 9.49v5.03h5.73v5.73h5.08V9.49z";

    /// <summary>
    /// The note of TikTok. The logo is that note in the colour of the text with a cyan and a red
    /// copy of it just off its edges: the copies are drawn by the page (surfaces.css), so the
    /// mark stays one path like the others.
    /// </summary>
    private const string TikTokMark =
        "M12.525.02c1.31-.02 2.61-.01 3.91-.02.08 1.53.63 3.09 1.75 4.17 1.12 1.11 2.7 1.62 4.24 1.79v4.03c-1.44-.05-2.89-.35-4.2-.97-.57-.26-1.1-.59-1.62-.93-.01 2.92.01 5.84-.02 8.75-.08 1.4-.54 2.79-1.35 3.94-1.31 1.92-3.58 3.17-5.91 3.21-1.43.08-2.86-.31-4.08-1.03-2.02-1.19-3.44-3.37-3.65-5.71-.02-.5-.03-1-.01-1.49.18-1.9 1.12-3.72 2.58-4.96 1.66-1.44 3.98-2.13 6.15-1.72.02 1.48-.04 2.96-.04 4.44-.99-.32-2.15-.23-3.02.37-.63.41-1.11 1.04-1.36 1.75-.21.51-.15 1.07-.14 1.61.24 1.64 1.82 3.02 3.5 2.87 1.12-.01 2.19-.66 2.77-1.61.19-.33.4-.67.41-1.06.1-1.79.06-3.57.07-5.36.01-4.03-.01-8.05.02-12.07z";

    /// <summary>The play mark of a platform this application does not know.</summary>
    private const string PlayMark = "M8 5v14l11-7z";

    /// <summary>Name the platform shows in its own interface (Twitch, YouTube, Kick, Facebook Gaming, TikTok).</summary>
    public static string? LabelOf(string? platform) =>
        MainChannelSettingModel.Platforms
            .FirstOrDefault(known => known.Value == platform)?.Label;

    /// <summary>
    /// Where the icon of a live leads: on Twitch and Kick the channel, on Facebook Gaming the
    /// page, on TikTok the live of the account, on YouTube the live
    /// control room of YouTube Studio (<see cref="YouTubeStudioUrl"/>), which is where a live there
    /// is managed.
    /// </summary>
    /// <param name="channelName">
    /// The channel of the configuration. The form of the configuration keeps the platform in the
    /// field named platform stream name (the choice between Twitch and YouTube) and the channel
    /// here, so a live started from the wizard has "twitch" as platform stream name.
    /// </param>
    /// <param name="platformStreamName">
    /// The same channel, for a live that came from the API, whose record names the channel there.
    /// </param>
    /// <param name="videoId">The video YouTube broadcasts the live as, when it is known.</param>
    public static string? UrlOf(string? streamUrl, string? channelName, string? platformStreamName, string? videoId = null)
    {
        if (PlatformOf(streamUrl) == "facebook") return FacebookProducerUrl;
        var name = (channelName ?? platformStreamName)?.Trim();
        if (string.IsNullOrEmpty(name))
        {
            return null;
        }

        return PlatformOf(streamUrl) switch
        {
            "twitch" => "https://www.twitch.tv/" + Uri.EscapeDataString(name),
            "youtube" => YouTubeStudioUrl(name, videoId),
            // A Kick channel is its name in lower case, as its address shows it.
            "kick" => "https://kick.com/" + Uri.EscapeDataString(name.ToLowerInvariant()),
            // A TikTok account is addressed by its handle, and its live has a page of its own.
            "tiktok" => "https://www.tiktok.com/@" + Uri.EscapeDataString(name.TrimStart('@')) + "/live",
            _ => null
        };
    }

    /// <summary>The public broadcast, for the preview and its link to the viewer's page.</summary>
    public static string? WatchUrlOf(string? streamUrl, string? channelName, string? platformStreamName, string? videoId = null)
    {
        var name = (channelName ?? platformStreamName)?.Trim();
        if (string.IsNullOrEmpty(name)) return null;
        return PlatformOf(streamUrl) switch
        {
            "youtube" => string.IsNullOrWhiteSpace(videoId)
                ? YouTubeChannelUrl(name) + "/live"
                : "https://www.youtube.com/watch?v=" + Uri.EscapeDataString(videoId),
            "kick" => LivePlatformEmbeds.KickChannel(name) is { } kick ? "https://kick.com/" + Uri.EscapeDataString(kick) : null,
            "facebook" => LivePlatformEmbeds.FacebookVideoUrl(name),
            "twitch" or "tiktok" => UrlOf(streamUrl, channelName, platformStreamName),
            _ => null
        };
    }

    /// <summary>
    /// The live control room of YouTube Studio for a live, as precise as what is known of it:
    /// <list type="bullet">
    /// <item>the video it is broadcast as - <c>studio.youtube.com/video/{id}/livestreaming</c>, the
    /// page of that broadcast, with its health, its chat and its end button;</item>
    /// <item>otherwise the channel, when the configuration names it by id -
    /// <c>studio.youtube.com/channel/{UC…}/livestreaming</c>;</item>
    /// <item>otherwise <c>/channel/UC/</c>, which Studio reads as the channel of whoever is signed
    /// in: a handle is not an address Studio takes, and the one signed in is the one streaming.</item>
    /// </list>
    /// Studio opens on the live in progress from the last two by itself.
    /// </summary>
    public static string YouTubeStudioUrl(string channelName, string? videoId)
    {
        if (!string.IsNullOrWhiteSpace(videoId))
        {
            return "https://studio.youtube.com/video/" + Uri.EscapeDataString(videoId.Trim()) + "/livestreaming";
        }

        var channel = channelName.Trim();
        return "https://studio.youtube.com/channel/"
            + (IsYouTubeChannelId(channel) ? Uri.EscapeDataString(channel) : "UC")
            + "/livestreaming";
    }

    /// <summary>
    /// The page of a YouTube channel. A channel has two public addresses and they do not take each
    /// other's names: the page of a handle is <c>/@handle</c>, and the page of a channel id is
    /// <c>/channel/UC...</c>. <c>/channel/madajeeita207</c> is not the channel of the handle
    /// madajeeita207, it is a page that does not exist, so which address to build is decided by
    /// what the configuration holds rather than by picking one.
    /// <para>This is the one place a YouTube channel address is built: the preview resolves the
    /// live to watch out of it (the icon of a live leads to Studio instead, see
    /// <see cref="YouTubeStudioUrl"/>).</para>
    /// </summary>
    public static string YouTubeChannelUrl(string name)
    {
        var channel = name.Trim();
        return IsYouTubeChannelId(channel)
            ? "https://www.youtube.com/channel/" + Uri.EscapeDataString(channel)
            : "https://www.youtube.com/@" + Uri.EscapeDataString(channel.TrimStart('@'));
    }

    /// <summary>
    /// A channel id is <c>UC</c> and twenty two more characters of the alphabet YouTube encodes
    /// them with, which is what tells one apart from a handle: a handle is free to be any length,
    /// but it is never this shape.
    /// </summary>
    private static bool IsYouTubeChannelId(string name) =>
        name.Length == 24
        && name.StartsWith("UC", StringComparison.Ordinal)
        && name.All(character => char.IsAsciiLetterOrDigit(character) || character is '-' or '_');
}
