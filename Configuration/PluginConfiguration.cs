using System;
using System.Collections.Generic;
using MediaBrowser.Model.Plugins;

namespace Jellyfin.Plugin.Torr2Jelly.Configuration;

public class TrackerRule
{
    public string Tracker { get; set; } = string.Empty;
    public bool Enabled { get; set; } = true;

    // Obsolete: tag allow-lists no longer influence any search result (see PluginConfiguration.FreeleechOnly). Kept so
    // configurations written by older versions still deserialize.
    public List<string> AllowedTags { get; set; } = new();

    public TrackerRule()
    {
    }

    public TrackerRule(string tracker, bool enabled, List<string> allowedTags)
    {
        Tracker = tracker;
        Enabled = enabled;
        AllowedTags = allowedTags;
    }
}

public class PluginConfiguration : BasePluginConfiguration
{
    /// <summary>
    /// Version of the configuration layout. <c>Plugin</c> runs a one-time migration for every stored
    /// configuration whose <see cref="ConfigVersion"/> is lower than this value.
    /// </summary>
    public const int CurrentConfigVersion = 2;

    // Configuration layout version (0 = written by a release that had no migrations). Managed by the plugin only.
    public int ConfigVersion { get; set; } = 0;

    /// <summary>
    /// Version of the audio-language settings: 0 = the Ukrainian-only ones of releases up to 1.10
    /// (<see cref="QualityUkrainianAudio"/>, <c>UkrUpgrade*</c>), migrated once to <see cref="PreferredAudioLanguage"/>
    /// and <c>AudioUpgrade*</c>. Managed by the plugin only.
    /// </summary>
    public const int CurrentAudioSettingsVersion = 1;

    public int AudioSettingsVersion { get; set; } = 0;

    // TorrServer Settings
    public string ExternalTorrServerUrl { get; set; } = "http://torrserver:8090";
    public string TorrServerStreamUrl { get; set; } = "http://torrserver:8090"; // URL written into .strm files for playback

    // A secret for the external backend's API: a token, sent as "Bearer" (a t2j-stream run on its own with a token),
    // or "user:password", sent as "Basic" (TorrServer accounts). Empty: no Authorization header, as before (a user and
    // password in ExternalTorrServerUrl are then sent as Basic). Never returned by GET Settings.
    public string ExternalTorrServerToken { get; set; } = string.Empty;

    // Playback: answer PlaybackInfo for TorrServer .strm items so clients take a path that works at once instead of
    // first trying the internal TorrServer URL directly (Api/PlaybackRouting.cs).
    public bool RouteStreamsThroughJellyfin { get; set; } = true;

    // Stream details (duration, video, audio and subtitle tracks) before the first playback (Engine/MediaProbe.cs).
    // On add: probe new .strm files while their torrent is active anyway. Backfill: the scheduled task wakes at most
    // ProbeBackfillMaxTorrents inactive torrents and probes at most ProbeBackfillMaxFiles files per run.
    public bool ProbeStreamsOnAdd { get; set; } = true;
    public int ProbeBackfillMaxTorrents { get; set; } = 5;
    public int ProbeBackfillMaxFiles { get; set; } = 40;

    // Also write the probed duration and tracks into the plugin's NFOs as <runtime> and <fileinfo><streamdetails>.
    // For Kodi and other readers: Jellyfin keeps them from its own probe (Engine/StreamDetailsNfo.cs).
    public bool WriteStreamDetailsNfo { get; set; } = false;

    // Torrent Cache & Performance
    // These are pushed to TorrServer only when ManageTorrServerSettings is on.
    public bool ManageTorrServerSettings { get; set; } = false;
    public int CacheSizeMb { get; set; } = 102400; // 100 GB default
    public int PreloadCachePercent { get; set; } = 3; // 3% of CacheSize (~3 GB for 100GB cache, starts in 2s, provides ~150s buffer)
    public int ReaderReadAHeadPercent { get; set; } = 95; // 95% sliding read-ahead buffer (recommended)
    public int TorrentDisconnectTimeout { get; set; } = 86400; // 86400 seconds = 24 hours seeding duration after playback
    public bool UseDiskCache { get; set; } = true;

    // Empty = TorrServer keeps its own TorrentsSavePath (an empty path is never pushed).
    public string DiskCachePath { get; set; } = string.Empty;

    // Peer-exchange settings pushed with the cache settings. Every release the plugin adds comes from a private
    // tracker, which forbids DHT and PEX (BEP 27); TorrServer can only switch them off globally.
    public bool DisableDht { get; set; } = true;
    public bool DisablePex { get; set; } = true;

    // TorrServer's UploadRateLimit, in KiB/s (TorrServer multiplies it by 1024). 0 = TorrServer default: no seeding,
    // only tit-for-tat while downloading. 5120 KiB/s = 5 MiB/s.
    public int UploadRateLimitKbps { get; set; } = 5120;

    // The embedded streaming engine (t2j-stream). Changed only through the Engine API, never by the settings form.
    public EngineConfiguration Engine { get; set; } = new();

    // Optional file holding the peer port forwarded by a VPN (e.g. Proton). Several candidate files may be given,
    // separated by ';': the first one that exists and holds a valid port is used. When set and managing TorrServer
    // settings, the port is pushed to TorrServer as PeersListenPort.
    public string ForwardedPortFilePath { get; set; } = string.Empty;

    // Search Indexer (Prowlarr / Torznab)
    public bool EnableProwlarr { get; set; } = true;
    public string ProwlarrUrl { get; set; } = string.Empty;
    public string ProwlarrApiKey { get; set; } = string.Empty;

    public bool EnableTorznab { get; set; } = false;
    public string TorznabUrl { get; set; } = string.Empty;
    public string TorznabApiKey { get; set; } = string.Empty;

    // TMDb (title lookup for placeholders): a v3 API key or a v4 read-access token (starts with "eyJ"). A secret.
    public string TmdbApiKey { get; set; } = string.Empty;

    // Permissions & Filters
    /// <summary>
    /// When true (the default, also for installations whose stored configuration lacks the element) searches return
    /// only freeleech releases (download volume factor 0 or an exact "freeleech" flag), for every user.
    /// </summary>
    public bool FreeleechOnly { get; set; } = true;

    // Obsolete: no longer influence any search result (superseded by FreeleechOnly). Kept so configurations written
    // by older versions still deserialize.
    public bool SearchOnlyGoldByDefault { get; set; } = false;
    public bool OnlyGoldTorrentsForNonAdmins { get; set; } = false;
    public List<string> DisabledTrackers { get; set; } = new();
    public List<TrackerRule> TrackerRules { get; set; } = new();
    public string DefaultLanguage { get; set; } = "uk"; // "uk" (default) or "en"

    /// <summary>Users who are not administrators may search the trackers (GET Search). Off: 403, and the page hides it.</summary>
    public bool AllowNonAdminSearch { get; set; } = false;

    /// <summary>Users who are not administrators may add releases (POST Torrents). Off: 403.</summary>
    public bool AllowNonAdminAdd { get; set; } = false;

    // Library & Storage
    public string MediaRootPath { get; set; } = "/media";
    public bool AutoSyncTorrents { get; set; } = true;
    public int AutoSyncIntervalMinutes { get; set; } = 15;

    /// <summary>
    /// "Trending now" may add a release that carries no IMDb/TMDb id (Toloka, Mazepa) when its name has the movie's
    /// exact title and year. Off by default: without ids only the name vouches for the release.
    /// </summary>
    public bool AutoPickAllowTitleMatch { get; set; } = false;

    // New episodes: a scheduled task that adds episodes of the library's series as they air (Engine/NewEpisodesService).
    public bool AutoEpisodesEnabled { get; set; } = true;
    public int AutoEpisodesIntervalMinutes { get; set; } = 180;

    /// <summary>Series searched on the trackers per run (TMDb is asked for every series that is due).</summary>
    public int AutoEpisodesMaxSeriesPerRun { get; set; } = 10;

    /// <summary>When the release a season came from was not updated, take the episodes from another release.</summary>
    public bool AutoEpisodesAllowOtherRelease { get; set; } = true;

    /// <summary>Also find a release for series that are only a placeholder in the library.</summary>
    public bool AutoEpisodesFillPlaceholders { get; set; } = false;

    /// <summary>Look for a release for every movie that is only a placeholder (same checks as "Trending now" Add).</summary>
    public bool AutoMoviesFillPlaceholders { get; set; } = true;

    /// <summary>Movie placeholders searched per run.</summary>
    public int AutoMoviesMaxPerRun { get; set; } = 5;

    /// <summary>TMDb ids of series that are not watched for new episodes.</summary>
    public List<string> AutoEpisodesDisabledSeries { get; set; } = new();

    // Quality profile (Engine/QualityProfile.cs): how the automatic picks (new episodes, placeholder movies, "Trending
    // now" Add, the switch to the preferred audio language) choose between releases. Manual adds are never filtered by it.

    /// <summary>
    /// The audio language the automatic picks look for (ISO 639-1: "uk", "en", "pl"...), or empty (the default): the
    /// language is not weighed at all, which suits trackers that carry one language anyway.
    /// </summary>
    public string PreferredAudioLanguage { get; set; } = string.Empty;

    /// <summary>"preferred" (releases with the language are ranked first) or "required" (others are refused).</summary>
    public string PreferredAudioMode { get; set; } = "preferred";

    /// <summary>Releases up to 1.10: Ukrainian audio "required", "preferred" or "any". Read once by the migration, then unused.</summary>
    public string QualityUkrainianAudio { get; set; } = "preferred";

    /// <summary>Highest resolution taken (720, 1080, 2160...); 0 = no limit. A release that does not say is allowed.</summary>
    public int QualityMaxResolution { get; set; } = 0;

    /// <summary>HDR / Dolby Vision: "prefer", "avoid" or "any".</summary>
    public string QualityHdrPreference { get; set; } = "any";

    /// <summary>Refuse Dolby Vision releases that name no HDR10 layer (they play with wrong colours without DV).</summary>
    public bool QualityRejectDolbyVisionWithoutHdr { get; set; } = false;

    /// <summary>Size limits of a movie and of one episode, in MB; 0 = no limit.</summary>
    public int QualityMinMovieSizeMb { get; set; } = 0;

    public int QualityMaxMovieSizeMb { get; set; } = 0;

    public int QualityMaxEpisodeSizeMb { get; set; } = 0;

    // The preferred audio language (Engine/AudioUpgradeService.cs): items known to lack it get a version in it once
    // one appears. Works only while PreferredAudioLanguage is set.
    public bool AudioUpgradeEnabled { get; set; } = true;

    /// <summary>Movies and seasons searched per run of the preferred-audio task.</summary>
    public int AudioUpgradeMaxPerRun { get; set; } = 5;

    /// <summary>Releases up to 1.10 (read once by the migration, then unused).</summary>
    public bool UkrUpgradeEnabled { get; set; } = true;

    /// <summary>Releases up to 1.10 (read once by the migration, then unused).</summary>
    public int UkrUpgradeMaxPerRun { get; set; } = 5;

    // Stale releases (Engine/StaleReleaseService.cs): a torrent the tracker replaced (a new .torrent in the same topic,
    // a trump, a deletion) is noticed and replaced by the release's current torrent, or another release of the title.
    public bool StaleCheckEnabled { get; set; } = true;

    /// <summary>Hours between two looks at one torrent's release in the trackers' search.</summary>
    public int StaleCheckIntervalHours { get; set; } = 24;

    /// <summary>Searches per run of the stale-release task (one search covers every torrent of a title).</summary>
    public int StaleSearchesPerRun { get; set; } = 10;

    /// <summary>Stale torrents replaced (or given a version) per run at most; 0 = only notice them.</summary>
    public int StaleReplacementsPerRun { get; set; } = 3;

    // Next-episode prewarm (Engine/NextEpisodePrewarmer.cs): while an episode plays, TorrServer fetches the start of the next.
    public bool PrewarmNextEpisodeEnabled { get; set; } = true;

    /// <summary>How much of the start of the next episode is fetched, in MB (its last 8 MB are fetched too).</summary>
    public int PrewarmMegabytes { get; set; } = 64;

    /// <summary>Seconds an episode must have played before the next one is prewarmed (short sessions wake nothing).</summary>
    public int PrewarmAfterSeconds { get; set; } = 120;

    // Notifications (Engine/Notifications): Telegram, active once a bot token and a chat id are set. Both are secrets.
    public bool TelegramEnabled { get; set; } = true;
    public string TelegramBotToken { get; set; } = string.Empty;
    public string TelegramChatId { get; set; } = string.Empty;
    public bool NotifyNewEpisodes { get; set; } = true;
    public bool NotifyPlaceholderFilled { get; set; } = true;
    public bool NotifyAudioUpgrade { get; set; } = true;

    /// <summary>Releases up to 1.10 (read once by the migration, then unused).</summary>
    public bool NotifyUkrUpgrade { get; set; } = true;
    public bool NotifyStaleReleases { get; set; } = true;
    public bool NotifyRequests { get; set; } = true;
    public bool NotifyFailures { get; set; } = true;

    /// <summary>Warn when the free space of the media or cache disk drops below this many GB; 0 = never.</summary>
    public int NotifyLowDiskSpaceGb { get; set; } = 20;
    // "I want to watch" requests (Engine/RequestService): any user looks a title up on TMDb and asks for it; an
    // approved request becomes a placeholder that the verified auto-pick fills.

    /// <summary>Whether users can send requests at all.</summary>
    public bool RequestsEnabled { get; set; } = true;

    /// <summary>Approve every request at once (an administrator's own requests are always approved).</summary>
    public bool RequestsAutoApprove { get; set; } = false;

    /// <summary>Requests one user (not an administrator) may send within <see cref="RequestsPerUserDays"/>; 0 = no limit.</summary>
    public int RequestsPerUserLimit { get; set; } = 5;

    /// <summary>The window of <see cref="RequestsPerUserLimit"/>, in days.</summary>
    public int RequestsPerUserDays { get; set; } = 7;

    // Renaming toggles
    public bool EnableMovieRenaming { get; set; } = true;
    public bool EnableShowRenaming { get; set; } = true;

    // STRM File & Folder Structure Templates
    public string MovieFolderTemplate { get; set; } = "{Title} ({Year})";
    public string MovieFileTemplate { get; set; } = "{Title} ({Year}).strm";
    public string ShowFolderTemplate { get; set; } = "{Title} ({Year})";
    public string ShowSeasonFolderTemplate { get; set; } = "Season {Season:00}";
    public string ShowEpisodeFileTemplate { get; set; } = "{Title} - {EpisodeTag}.strm";

    // Categories (initialized empty to prevent XmlSerializer from appending to defaults upon deserialization)
    public List<CategoryMapping> Categories { get; set; } = new();

    /// <summary>
    /// Default categories of a fresh installation. The folders are relative: they are resolved under
    /// <see cref="MediaRootPath"/> (or the Jellyfin library root when that folder does not exist).
    /// </summary>
    public static List<CategoryMapping> GetDefaultCategories() => new()
    {
        new CategoryMapping("Movies", "movies", "movie", new List<int> { 2000, 2010, 2020, 2030, 2040, 2045, 2050, 2060, 2070 }, true),
        new CategoryMapping("Shows", "shows", "show", new List<int> { 5000, 5010, 5020, 5030, 5040, 5045, 5050, 5060 }, true),
        new CategoryMapping("Cartoons", "cartoons", "movie", new List<int> { 2000, 5000 }, false),
        new CategoryMapping("Anime", "anime", "show", new List<int> { 5070 }, false)
    };

    /// <summary>
    /// The absolute default categories that releases up to 1.0.18 used when none were stored. Only the one-time
    /// migration of an existing installation uses them, so its .strm files keep resolving to the same folders.
    /// </summary>
    public static List<CategoryMapping> GetLegacyDefaultCategories() => new()
    {
        new CategoryMapping("Movies", "/mnt/sdb/media/movies", "movie", new List<int> { 2000, 2010, 2020, 2030, 2040, 2045, 2050, 2060, 2070 }, true),
        new CategoryMapping("Shows", "/mnt/sdb/media/shows", "show", new List<int> { 5000, 5010, 5020, 5030, 5040, 5045, 5050, 5060 }, true),
        new CategoryMapping("Cartoons", "/mnt/sdb/media/cartoons", "movie", new List<int> { 2000, 5000 }, false),
        new CategoryMapping("Anime", "/mnt/sdb/media/anime", "show", new List<int> { 5070 }, false)
    };

    public void DeduplicateCategories()
    {
        if (Categories == null || Categories.Count == 0)
        {
            Categories = GetDefaultCategories();
            return;
        }

        var unique = new List<CategoryMapping>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var cat in Categories)
        {
            if (cat == null || string.IsNullOrWhiteSpace(cat.Name)) continue;
            if (seenNames.Add(cat.Name.Trim()))
            {
                unique.Add(cat);
            }
        }
        Categories = unique.Count > 0 ? unique : GetDefaultCategories();
    }

    // Keeps the obsolete AllowedTags of stored rules populated (they no longer filter anything).
    public void NormalizeTrackerRules()
    {
        if (TrackerRules == null)
        {
            TrackerRules = new List<TrackerRule>();
            return;
        }

        var allKnown = new List<string> { "freeleech", "halfleech", "bronze", "internal", "exclusive", "doubleupload", "regular" };
        foreach (var rule in TrackerRules)
        {
            if (rule == null) continue;
            if (rule.AllowedTags == null || rule.AllowedTags.Count == 0)
            {
                rule.AllowedTags = new List<string>(allKnown);
            }
        }
    }

    public PluginConfiguration()
    {
    }
}
