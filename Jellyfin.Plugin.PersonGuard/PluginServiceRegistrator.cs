using Jellyfin.Plugin.PersonGuard.Configuration;
using Jellyfin.Plugin.PersonGuard.Services;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Plugins;
using Microsoft.Extensions.DependencyInjection;

namespace Jellyfin.Plugin.PersonGuard;

/// <summary>
/// Registers PersonGuard services with Jellyfin's DI container.
/// </summary>
public class PluginServiceRegistrator : IPluginServiceRegistrator
{
    /// <inheritdoc />
    public void RegisterServices(IServiceCollection serviceCollection, IServerApplicationHost applicationHost)
    {
        serviceCollection.AddSingleton<IPersonGuardConfigProvider, PluginConfigProvider>();
        serviceCollection.AddSingleton<PersonGuardEngine>();
        serviceCollection.AddHostedService<PersonGuardHostedService>();
    }
}
