using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using Emby.Naming.ExternalFiles;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Providers;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace StrmTool.Tests;

public class StrmExternalFilesPatchTests
{
    [Fact]
    public void EmbeddedHarmonyDoesNotRequireVersionSpecificAssemblyBinding()
    {
        var plugin = typeof(Plugin).Assembly;
        Assert.Contains("StrmTool.0Harmony.dll", plugin.GetManifestResourceNames());
        Assert.DoesNotContain(plugin.GetReferencedAssemblies(), a => a.Name == "0Harmony");
    }

    // Mirror the inherited method shared by Jellyfin's audio and subtitle resolvers.
    private class Resolver
    {
        public IReadOnlyList<ExternalPathParserResult> Candidates { get; set; }

        [MethodImpl(MethodImplOptions.NoInlining)]
        public IReadOnlyList<ExternalPathParserResult> GetExternalFiles(Video video, IDirectoryService service, bool clearCache)
            => Candidates ?? service.GetFilePaths(Path.GetDirectoryName(video.Path), clearCache)
                .Select(path => new ExternalPathParserResult(path)).ToArray();
    }

    private sealed class SubtitleResolver : Resolver { }
    private sealed class AudioResolver : Resolver { }

    private static void ApplyPatch()
    {
        var patch = typeof(Plugin).Assembly.GetType("StrmTool.StrmExternalFilesPatch", true);
        var apply = patch.GetMethod("Apply", BindingFlags.NonPublic | BindingFlags.Static);
        apply.Invoke(null, new object[] { typeof(SubtitleResolver), typeof(AudioResolver), NullLogger.Instance });
    }

    [Fact]
    public void AudioCandidatesExcludeOnlyStrmWithoutMutatingSharedResults()
    {
        ApplyPatch();
        var video = new Video { Path = "Film.mkv" };
        var japanese = new ExternalPathParserResult("Film.ja.flac", isDefault: true);
        var commentary = new ExternalPathParserResult("Film.strm115.commentary.ac3");
        var files = new[] { new ExternalPathParserResult("Film.strm"), japanese,
            new ExternalPathParserResult("Film.strm115.STRM"), commentary };
        var audio = new AudioResolver { Candidates = files };
        Assert.Equal(new[] { japanese, commentary }, audio.GetExternalFiles(video, null, false));
        Assert.Equal(4, files.Length);
        Assert.Same(files, new SubtitleResolver { Candidates = files }.GetExternalFiles(video, null, false));
        Assert.Same(files, new Resolver { Candidates = files }.GetExternalFiles(video, null, false));

        audio.Candidates = new[] { files[0] };
        Assert.Empty(audio.GetExternalFiles(video, null, true));
        audio.Candidates = new[] { japanese };
        Assert.Same(audio.Candidates, audio.GetExternalFiles(video, null, false));
    }

    [Fact]
    public void PatchExtendsOnlyStrmSubtitleScansAndPreservesNativeResults()
    {
        ApplyPatch();
        var folder = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var video = new Video { Path = Path.Combine(folder, "Film.STRM") };
            var native = Path.Combine(folder, "Film.en.srt");
            var meta = Path.Combine(folder, "strmmeta");
            var subtitle = Path.Combine(meta, "Film.zh.default.ass");
            var service = DispatchProxy.Create<IDirectoryService, MediaInfoServiceTests.TestProxy>();
            bool fail = false;
            var original = new List<string> { native };
            ((MediaInfoServiceTests.TestProxy)service).Handler = (method, args) =>
            {
                Assert.Equal("GetFilePaths", method.Name);
                if ((string)args[0] == folder)
                    return original;

                Assert.Equal(meta, args[0]);
                Assert.True((bool)args[1]);
                if (fail)
                    throw new UnauthorizedAccessException();

                return new[] { subtitle, subtitle, Path.Combine(meta, "Other.srt") };
            };

            var resolver = new SubtitleResolver();
            IEnumerable<string> Paths(Resolver instance, Video item, bool clearCache) =>
                instance.GetExternalFiles(item, service, clearCache).Select(file => file.Path);
            Assert.Equal(original, Paths(resolver, video, false));
            Directory.CreateDirectory(meta);
            File.WriteAllText(subtitle, "");
            File.WriteAllText(Path.Combine(meta, "Other.srt"), "");
            Assert.Equal(new[] { native, subtitle }, Paths(resolver, video, true));
            Assert.Single(original);
            Assert.Equal(original, Paths(new Resolver(), video, false));
            Assert.Equal(original, Paths(resolver, new Video { Path = Path.Combine(folder, "Film.mkv") }, false));
            File.Delete(subtitle);
            Assert.Equal(new[] { native }, Paths(resolver, video, true));
            fail = true;
            Assert.Equal(original, Paths(resolver, video, true));
        }
        finally
        {
            Directory.Delete(folder, true);
        }
    }
}
