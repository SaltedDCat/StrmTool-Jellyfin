using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.Loader;
using Emby.Naming.ExternalFiles;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using MediaBrowser.Model.IO;
using Microsoft.Extensions.Logging;

namespace StrmTool;

// Both resolvers inherit the same video overload. Keep changes local to each
// invocation so the library's shared directory cache and other resolvers are untouched.
internal static class StrmExternalFilesPatch
{
    private const string Owner = "StrmTool.StrmMetaSubtitles";
    private static Type _subtitleResolver;
    private static Type _audioResolver;
    private static ILogger _logger;

    private static volatile PatchStatus _status = new("Pending", "Pending", null);
    internal static PatchStatus Status => _status;

    public static void Install(ILogger logger)
    {
        try
        {
            var resolver = Type.GetType("MediaBrowser.Providers.MediaInfo.SubtitleResolver, MediaBrowser.Providers", true);
            var audio = resolver.Assembly.GetType("MediaBrowser.Providers.MediaInfo.AudioResolver");
            Apply(resolver, audio, logger);
            _status = new PatchStatus("Enabled", _audioResolver != null ? "Enabled" : "UnsupportedAudio",
                HarmonyAssembly.Value.GetName().Version?.ToString());
            logger.LogInformation("Enabled strmmeta subtitle discovery");
            if (_audioResolver != null)
                logger.LogInformation("Enabled STRM exclusion from video external audio discovery");
        }
        catch (Exception ex)
        {
            var reason = !HarmonyAssembly.IsValueCreated ? "InitializationFailed" : "PatchFailed";
            _status = new PatchStatus(reason, reason, HarmonyAssembly.IsValueCreated
                ? HarmonyAssembly.Value.GetName().Version?.ToString() : null);
            logger.LogWarning(ex, "Could not patch video external file discovery. Native scanning remains available");
        }
    }

    private static readonly Lazy<Assembly> HarmonyAssembly = new(LoadHarmony);

    private static Assembly LoadHarmony()
    {
        // Generated Harmony code cannot reference Jellyfin's collectible plugin context.
        // Older MonoMod builds (e.g. Harmony 2.3.3) cannot emit locals on .NET 10.
        var existing = AssemblyLoadContext.Default.Assemblies.FirstOrDefault(a => a.GetName().Name == "0Harmony");
        if (existing?.GetName().Version is { Major: 2 } version && version >= new Version(2, 4, 2, 0))
            return existing;

        var context = new AssemblyLoadContext("StrmTool.Harmony");
        using var resource = typeof(StrmExternalFilesPatch).Assembly.GetManifestResourceStream("StrmTool.0Harmony.dll")
            ?? throw new InvalidOperationException("Embedded Harmony dependency is missing");
        return context.LoadFromStream(resource);
    }

    internal static void Apply(Type resolver, Type audioResolver, ILogger logger)
    {
        var assembly = HarmonyAssembly.Value;
        // Resolve MonoMod's generated IL proxy against the same Harmony instance.
        using var scope = AssemblyLoadContext.EnterContextualReflection(assembly);
        logger.LogInformation("Using {Harmony} for video external file discovery", assembly.FullName);

        // A compile-time reference would force the CLR to bind to >= 2.4.3 before
        // running this method. Bind the public Harmony 2 API on the selected assembly.
        var harmony = assembly.GetType("HarmonyLib.Harmony", true);
        var method = assembly.GetType("HarmonyLib.HarmonyMethod", true);
        var target = resolver.BaseType.GetMethod("GetExternalFiles", new[] { typeof(Video), typeof(IDirectoryService), typeof(bool) })
            ?? throw new MissingMethodException(resolver.FullName, "GetExternalFiles");
        var info = harmony.GetMethod("GetPatchInfo", new[] { typeof(MethodBase) })?.Invoke(null, new object[] { target });
        if (info?.GetType().GetProperty("Owners")?.GetValue(info) is IEnumerable<string> owners && owners.Contains(Owner))
            return;

        var patch = harmony.GetMethod("Patch", new[] { typeof(MethodBase), method, method, method, method })
            ?? throw new MissingMethodException(harmony.FullName, "Patch");
        object Hook(string name) => Activator.CreateInstance(method,
            typeof(StrmExternalFilesPatch).GetMethod(name, BindingFlags.NonPublic | BindingFlags.Static));

        // A change to Jellyfin's audio resolver should not disable strmmeta subtitles.
        if (audioResolver == null || !target.DeclaringType.IsAssignableFrom(audioResolver)
            || target.ReturnType != typeof(IReadOnlyList<ExternalPathParserResult>))
        {
            logger.LogWarning("Unsupported audio resolver. Keeping native external audio discovery");
            audioResolver = null;
        }

        _subtitleResolver = resolver;
        _audioResolver = audioResolver;
        _logger = logger;
        patch.Invoke(Activator.CreateInstance(harmony, Owner),
            new object[] { target, Hook(nameof(Prefix)), audioResolver == null ? null : Hook(nameof(Postfix)), null, null });
    }

    // Jellyfin 12.1 lists e.g. Film.strm115.strm as an audio candidate for
    // Film.mkv, but skips .strm when reading external streams. ProbeProvider
    // otherwise sees a changed audio list and re-probes the video on every scan.
    private static void Postfix(object __instance, ref IReadOnlyList<ExternalPathParserResult> __result)
    {
        if (!_audioResolver.IsInstanceOfType(__instance) || __result.Count == 0)
            return;

        static bool IsStrm(ExternalPathParserResult file) =>
            file.Path.EndsWith(".strm", StringComparison.OrdinalIgnoreCase);

        if (__result.Any(IsStrm))
            __result = __result.Where(file => !IsStrm(file)).ToArray();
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
