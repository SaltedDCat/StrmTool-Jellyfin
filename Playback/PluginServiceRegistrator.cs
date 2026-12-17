using System;
using System.Linq;
using MediaBrowser.Controller;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Plugins;
using MediaBrowser.Controller.Trickplay;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using StrmTool.Trickplay;

namespace StrmTool
{
    public class PluginServiceRegistrator : IPluginServiceRegistrator
    {
        public static bool IsRegistered { get; private set; }

        public void RegisterServices(IServiceCollection services, IServerApplicationHost applicationHost)
        {
            IsRegistered = Decorate<IMediaSourceManager>(services, (sp, inner, ownsInner) =>
                new StrmMediaSourceManagerDecorator(inner, sp.GetRequiredService<ILogger<StrmMediaSourceManagerDecorator>>(), ownsInner));

            // Resolve ILibraryManager only at request time to avoid a startup dependency cycle.
            Decorate<IPathManager>(services, (sp, inner, _) => new ReplacementPathManager(inner,
                (path, type) => sp.GetRequiredService<ILibraryManager>().GetNewItemId(path, type),
                sp.GetRequiredService<ILogger<ReplacementPathManager>>()));
            Decorate<ITrickplayManager>(services, (sp, inner, _) =>
            {
                var reader = new SidecarReader(sp.GetRequiredService<IImageEncoder>(),
                    sp.GetRequiredService<IServerConfigurationManager>(), sp.GetRequiredService<IPathManager>(),
                    sp.GetRequiredService<IMemoryCache>(), sp.GetRequiredService<ILogger<SidecarReader>>());
                return new SidecarManager(inner, reader, id => sp.GetRequiredService<ILibraryManager>().GetItemById(id));
            });
        }

        private static bool Decorate<T>(IServiceCollection services, Func<IServiceProvider, T, bool, T> decorate)
            where T : class
        {
            var existing = services.LastOrDefault(d => !d.IsKeyedService && d.ServiceType == typeof(T));
            if (existing == null)
            {
                Console.Error.WriteLine($"[StrmTool] Warning: {typeof(T).Name} not registered; skipping its decorator.");
                return false;
            }

            services[services.IndexOf(existing)] = ServiceDescriptor.Describe(typeof(T), sp =>
            {
                var inner = existing.ImplementationInstance ?? existing.ImplementationFactory?.Invoke(sp)
                    ?? ActivatorUtilities.CreateInstance(sp, existing.ImplementationType);
                return decorate(sp, (T)inner, existing.ImplementationInstance == null);
            }, existing.Lifetime);
            return true;
        }
    }
}
