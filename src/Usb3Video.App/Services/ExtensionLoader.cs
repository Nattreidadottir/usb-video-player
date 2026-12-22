using System.Reflection;
using System.Runtime.Loader;
using System.IO;
using Usb3Video.Core.Contracts;
using Usb3Video.Core.Services;

namespace Usb3Video.App.Services;

/// <summary>
/// Discovers optional IPlayerExtension implementations dropped into the user extensions folder.
/// No extension is required for the player to work.
/// </summary>
public static class ExtensionLoader
{
    public static IReadOnlyList<IPlayerExtension> LoadAll(IPlayerHost host, IAppLog log)
    {
        var loaded = new List<IPlayerExtension>();
        var directory = AppPaths.ExtensionsDirectory;
        if (!Directory.Exists(directory)) return loaded;

        foreach (var file in Directory.EnumerateFiles(directory, "*.dll", SearchOption.TopDirectoryOnly))
        {
            try
            {
                var assembly = AssemblyLoadContext.Default.LoadFromAssemblyPath(Path.GetFullPath(file));
                foreach (var type in assembly.GetTypes())
                {
                    if (type.IsAbstract || !typeof(IPlayerExtension).IsAssignableFrom(type)) continue;
                    if (type.GetConstructor(Type.EmptyTypes) is null) continue;
                    if (Activator.CreateInstance(type) is not IPlayerExtension extension) continue;
                    extension.Initialize(host);
                    loaded.Add(extension);
                    log.Info($"已加载扩展：{extension.DisplayName}（{extension.Id}）");
                }
            }
            catch (Exception ex)
            {
                log.Warn($"加载扩展 {Path.GetFileName(file)} 失败：{ex.Message}");
            }
        }
        return loaded;
    }
}
