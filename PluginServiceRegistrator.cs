using System;
using System.Net;
using System.Net.Http;
using System.Threading;
using MediaBrowser.Common;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Microsoft.Extensions.Logging;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
using Jellyfin.Plugin.Torr2Jelly.Daemon.Embedded;
using Jellyfin.Plugin.Torr2Jelly.Engine;
using Jellyfin.Plugin.Torr2Jelly.Search;
using Jellyfin.Plugin.Torr2Jelly.Web;

namespace Jellyfin.Plugin.Torr2Jelly;

public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddHttpClient();
        serviceCollection.AddHttpClient("DiscoveryMetadata", client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { AllowAutoRedirect = false });

        // Link resolution must see a redirect to a magnet link instead of following it (nothing can fetch "magnet:").
        serviceCollection.AddHttpClient(TorrentLinkResolver.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20))
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler
            {
                AllowAutoRedirect = false,
                AutomaticDecompression = DecompressionMethods.All
            });

        // The embedded engine (t2j-stream): files, binary, API, supervisor and the switch between the backends.
        serviceCollection.AddSingleton(sp => new EnginePaths(sp.GetRequiredService<IApplicationPaths>().DataPath));
        serviceCollection.AddSingleton(_ => EngineAssetManifest.LoadEmbedded());
        serviceCollection.AddSingleton(sp => new EngineBinaryProvider(
            sp.GetRequiredService<ILoggerFactory>().CreateLogger<EngineBinaryProvider>(),
            sp.GetRequiredService<IHttpClientFactory>(),
            sp.GetRequiredService<EnginePaths>(),
            sp.GetRequiredService<EngineAssetManifest>()));
        serviceCollection.AddTransient<BackendAuthHandler>();
        serviceCollection.AddHttpClient(EngineBinaryProvider.HttpClientName, client => client.Timeout = TimeSpan.FromMinutes(10));
        serviceCollection.AddHttpClient(EngineApiClient.HttpClientName)
            .ConfigurePrimaryHttpMessageHandler(() => new SocketsHttpHandler { UseProxy = false })
            .AddHttpMessageHandler<BackendAuthHandler>();

        // The plugin's TorrServer-API clients carry the engine's token to the embedded engine, and the configured secret
        // to the external backend.
        serviceCollection.AddHttpClient("TorrClient").AddHttpMessageHandler<BackendAuthHandler>();
        serviceCollection.AddHttpClient("TorrDaemonClient").AddHttpMessageHandler<BackendAuthHandler>();
        serviceCollection.AddSingleton<EngineApiClient>();
        serviceCollection.AddSingleton<EngineManager>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<EngineManager>());

        serviceCollection.AddSingleton<TorrServerDaemonManager>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<TorrServerDaemonManager>());
        serviceCollection.AddSingleton<TorrClientService>();
        serviceCollection.AddSingleton<TorrentLinkResolver>();
        serviceCollection.AddSingleton<MediaProbeCache>();
        serviceCollection.AddSingleton<StrmEngine>();
        serviceCollection.AddSingleton<MediaProbeService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<MediaProbeService>());
        serviceCollection.AddSingleton<EngineModeService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<EngineModeService>());
        serviceCollection.AddSingleton<TmdbClient>();
        serviceCollection.AddSingleton<ImdbRatings>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<ImdbRatings>());
        serviceCollection.AddSingleton<MovieDiscoveryService>();
        serviceCollection.AddSingleton<DiscoveryJobs>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<DiscoveryJobs>());
        serviceCollection.AddSingleton<PlaceholderTitleResolver>();
        serviceCollection.AddSingleton<NewEpisodesService>();
        serviceCollection.AddSingleton<PlaceholderMoviesService>();
        serviceCollection.AddSingleton<WatchedStateGuard>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<WatchedStateGuard>());
        // Phase 3 features: notifications, next-episode prewarm, the switch to the preferred audio language.
        // The bot token is part of the request path: the client's request logging (URI at Information) stays off.
        serviceCollection.AddHttpClient(Engine.Notifications.TelegramChannel.HttpClientName, client => client.Timeout = TimeSpan.FromSeconds(20))
            .RemoveAllLoggers();
        serviceCollection.AddSingleton<ReleaseOrigins>();
        serviceCollection.AddSingleton<TorrentGrabMemory>();
        serviceCollection.AddSingleton<StaleReleaseService>();
        serviceCollection.AddSingleton<ItemRefresher>();
        serviceCollection.AddSingleton<Engine.Notifications.INotificationChannel, Engine.Notifications.TelegramChannel>();
        serviceCollection.AddSingleton<Engine.Notifications.Notifier>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Engine.Notifications.Notifier>());
        serviceCollection.AddSingleton<Engine.Notifications.HealthMonitor>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<Engine.Notifications.HealthMonitor>());
        serviceCollection.AddSingleton<AudioUpgradeService>();
        serviceCollection.AddHttpClient(NextEpisodePrewarmer.HttpClientName, client => client.Timeout = Timeout.InfiniteTimeSpan);
        serviceCollection.AddSingleton<NextEpisodePrewarmer>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<NextEpisodePrewarmer>());
        serviceCollection.AddSingleton<ProwlarrSearchProvider>();
        serviceCollection.AddSingleton<TorznabSearchProvider>();
        serviceCollection.AddSingleton<TorrentSearchService>();
        serviceCollection.AddSingleton<RunJournal>();
        serviceCollection.AddSingleton<StorageProbe>();
        serviceCollection.AddSingleton<ItemVisibility>();
        serviceCollection.AddSingleton<RequestStore>();
        serviceCollection.AddSingleton<RequestService>();

        // Adds the search script to the web client's index.html while it is served. The web directory is read-only
        // in the official Docker image and reset by every update, so the file itself cannot be patched there.
        serviceCollection.AddTransient<IStartupFilter, WebIndexInjectionStartupFilter>();

        // Answers PlaybackInfo for TorrServer .strm items so clients do not first try the internal TorrServer URL.
        serviceCollection.AddTransient<IStartupFilter, PlaybackRoutingStartupFilter>();
    }
}
