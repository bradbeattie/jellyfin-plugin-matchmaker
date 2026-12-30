using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.AspNetCore.Hosting;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.Matchmaker;

/// <summary>
/// Registers the shared index and scoring service, so both providers and the settings page
/// use one copy of the index.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<Plot.PlotService>();
        serviceCollection.AddSingleton<LibraryFeatureIndex>();
        serviceCollection.AddSingleton<SimilarityService>();
        serviceCollection.AddTransient<IStartupFilter, Web.ReasonsScriptFilter>();
    }
}
