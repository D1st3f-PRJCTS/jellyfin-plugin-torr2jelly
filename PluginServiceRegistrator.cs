using System;
using System.Net;
using System.Net.Http;
using MediaBrowser.Common;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;
using Jellyfin.Plugin.Torr2Jelly.Api;
using Jellyfin.Plugin.Torr2Jelly.Daemon;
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

        serviceCollection.AddSingleton<TorrServerDaemonManager>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<TorrServerDaemonManager>());
        serviceCollection.AddSingleton<TorrClientService>();
        serviceCollection.AddSingleton<TorrentLinkResolver>();
        serviceCollection.AddSingleton<MediaProbeCache>();
        serviceCollection.AddSingleton<StrmEngine>();
        serviceCollection.AddSingleton<MediaProbeService>();
        serviceCollection.AddHostedService(sp => sp.GetRequiredService<MediaProbeService>());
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
        serviceCollection.AddSingleton<ProwlarrSearchProvider>();
        serviceCollection.AddSingleton<TorznabSearchProvider>();
        serviceCollection.AddSingleton<TorrentSearchService>();

        // Adds the search script to the web client's index.html while it is served. The web directory is read-only
        // in the official Docker image and reset by every update, so the file itself cannot be patched there.
        serviceCollection.AddTransient<IStartupFilter, WebIndexInjectionStartupFilter>();

        // Answers PlaybackInfo for TorrServer .strm items so clients do not first try the internal TorrServer URL.
        serviceCollection.AddTransient<IStartupFilter, PlaybackRoutingStartupFilter>();
    }
}
