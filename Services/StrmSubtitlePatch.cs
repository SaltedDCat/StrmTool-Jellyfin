using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using HarmonyLib;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace StrmTool;

// GetExternalFiles is shared by subtitle discovery and Jellyfin's change detection.
// Wrap only this invocation so the library's directory cache never gains extra files.
internal static class StrmSubtitlePatch
{
    private const string Owner = "StrmTool.StrmMetaSubtitles";
    private static Type _subtitleResolver;
    private static ILogger _logger;

    public static void Install(ILogger logger)
    {
        try
        {
            var resolver = Type.GetType("MediaBrowser.Providers.MediaInfo.SubtitleResolver, MediaBrowser.Providers", true);
            Apply(resolver, logger);
            logger.LogInformation("Enabled strmmeta subtitle discovery");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not enable strmmeta subtitles. Native subtitle scanning remains available");
        }
    }

    internal static void Apply(Type resolver, ILogger logger)
    {
        // Harmony emits non-collectible code. Jellyfin's collectible PluginLoadContext
        // cannot supply its assembly to that code. Load the bundled dependency before
        // JIT-compiling any method with Harmony references.
        if (!AssemblyLoadContext.Default.Assemblies.Any(a => a.GetName().Name == "0Harmony"))
        {
            using var resource = typeof(StrmSubtitlePatch).Assembly.GetManifestResourceStream("StrmTool.0Harmony.dll");
            AssemblyLoadContext.Default.LoadFromStream(resource);
        }

        Patch(resolver, logger);
    }

    [MethodImpl(MethodImplOptions.NoInlining)]
    private static void Patch(Type resolver, ILogger logger)
    {
        var target = resolver.BaseType.GetMethod("GetExternalFiles", new[] { typeof(Video), typeof(IDirectoryService), typeof(bool) })
            ?? throw new MissingMethodException(resolver.FullName, "GetExternalFiles");
        _subtitleResolver = resolver;
        _logger = logger;
        if (Harmony.GetPatchInfo(target)?.Owners.Contains(Owner) != true)
        {
            new Harmony(Owner).Patch(target, prefix: new HarmonyMethod(typeof(StrmSubtitlePatch), nameof(Prefix)));
        }
    }

    private static void Prefix(object __instance, Video __0, ref IDirectoryService __1)
    {
        if (!_subtitleResolver.IsInstanceOfType(__instance) ||
            !string.Equals(Path.GetExtension(__0.Path), ".strm", StringComparison.OrdinalIgnoreCase))
            return;

        var folder = Path.GetDirectoryName(__0.Path);
        if (!string.IsNullOrEmpty(folder))
            __1 = new SubtitleDirectory(__1, folder, Path.GetFileNameWithoutExtension(__0.Path), _logger);
    }

    private sealed class SubtitleDirectory(IDirectoryService inner, string folder, string stem, ILogger logger)
        : IDirectoryService
    {
        public IReadOnlyList<string> GetFilePaths(string path, bool clearCache)
        {
            var original = inner.GetFilePaths(path, clearCache);
            if (!StrmPathHelper.PathComparer.Equals(path, folder))
                return original;

            var meta = Path.Combine(folder, "strmmeta");
            try
            {
                var directory = new DirectoryInfo(meta);
                if (!directory.Exists || directory.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    return original;

                // Jellyfin handles delimiters, extensions, language flags and VobSub pairs.
                var extra = inner.GetFilePaths(meta, clearCache)
                    .Where(file => Path.GetFileName(file).StartsWith(stem, StringComparison.OrdinalIgnoreCase)
                        && StrmPathHelper.PathComparer.Equals(Path.GetDirectoryName(file), meta)
                        && new FileInfo(file) is { Exists: true, LinkTarget: null });
                return original.Union(extra, StrmPathHelper.PathComparer).ToArray();
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Security.SecurityException)
            {
                logger.LogWarning(ex, "Cannot read subtitles in {Directory}", meta);
                return original;
            }
        }

        public IReadOnlyList<string> GetFilePaths(string path) => GetFilePaths(path, false);
        public FileSystemMetadata[] GetFileSystemEntries(string path) => inner.GetFileSystemEntries(path);
        public List<FileSystemMetadata> GetDirectories(string path) => inner.GetDirectories(path);
        public List<FileSystemMetadata> GetFiles(string path) => inner.GetFiles(path);
        public FileSystemMetadata GetFile(string path) => inner.GetFile(path);
        public FileSystemMetadata GetDirectory(string path) => inner.GetDirectory(path);
        public FileSystemMetadata GetFileSystemEntry(string path) => inner.GetFileSystemEntry(path);
        public void Invalidate(string path) => inner.Invalidate(path);
        public void Move(string source, string destination) => inner.Move(source, destination);
        public bool IsAccessible(string path) => inner.IsAccessible(path);
    }
}
