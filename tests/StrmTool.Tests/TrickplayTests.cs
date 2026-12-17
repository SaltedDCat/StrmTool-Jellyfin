using System;
using System.Collections.Generic;
using System.IO;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Drawing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace StrmTool.Tests;

public sealed partial class MediaInfoServiceTests
{
    private sealed class PreviewVideo : Video
    {
        public override bool HasLocalAlternateVersions => false;
    }

    private static ServiceProvider PreviewServices(Video video, string internalRoot)
    {
        var services = new ServiceCollection();
        services.AddMemoryCache();
        services.AddSingleton(typeof(ILogger<>), typeof(NullLogger<>));
        services.AddSingleton(Proxy<IMediaSourceManager>((m, _) => throw new NotSupportedException(m.Name)));
        services.AddSingleton(Proxy<IServerConfigurationManager>((method, _) =>
            method.Name == "get_Configuration" ? new ServerConfiguration { TrickplayOptions = new() { Interval = 10000 } }
                : throw new NotSupportedException(method.Name)));
        services.AddSingleton(Proxy<IImageEncoder>((m, _) =>
            m.Name == nameof(IImageEncoder.GetImageSize) ? new ImageDimensions(320, 180) : throw new NotSupportedException(m.Name)));
        services.AddSingleton(Proxy<ILibraryManager>((m, args) => m.Name switch
        {
            nameof(ILibraryManager.GetItemById) when video.Id.Equals(args[0]) => video,
            nameof(ILibraryManager.GetNewItemId) when video.Path.Equals(args[0]) => video.Id,
            _ => throw new NotSupportedException(m.Name)
        }));
        services.AddSingleton(Proxy<IPathManager>((m, args) =>
        {
            var item = (BaseItem)args[0];
            string sidecar = Path.ChangeExtension(item.Path, ".trickplay");
            string data = Path.Combine(internalRoot, item.Id.ToString("N"));
            return m.Name switch
            {
                nameof(IPathManager.GetTrickplayDirectory) => (bool)args[1] ? sidecar : data,
                nameof(IPathManager.GetExtractedDataPaths) => new[] { data, sidecar, "subtitles" },
                _ => throw new NotSupportedException(m.Name)
            };
        }));
        services.AddSingleton(Proxy<ITrickplayManager>((m, args) => m.Name switch
        {
            nameof(ITrickplayManager.GetTrickplayManifest) =>
                Task.FromResult(new Dictionary<string, Dictionary<int, TrickplayInfo>>()),
            nameof(ITrickplayManager.GetTrickplayResolutions) =>
                Task.FromResult(new Dictionary<int, TrickplayInfo> { [640] = new() { Width = 640 } }),
            nameof(ITrickplayManager.GetHlsPlaylist) => Task.FromResult("native"),
            nameof(ITrickplayManager.GetTrickplayTilePathAsync) => Task.FromResult("native.jpg"),
            _ => throw new NotSupportedException(m.Name)
        }));
        new PluginServiceRegistrator().RegisterServices(services, null);
        return services.BuildServiceProvider();
    }

    private static string WriteTile(string root, string layout, int index, string content = "tile")
    {
        var directory = Directory.CreateDirectory(Path.Combine(root, layout));
        var path = Path.Combine(directory.FullName, $"{index}.jpg");
        File.WriteAllText(path, content);
        return path;
    }

    [Fact]
    public async Task TrickplayMergesWidthsPrefersSidecarsAndBoundsTheLastSheet()
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var video = new PreviewVideo { Id = Guid.NewGuid(), Path = Path.Combine(dir.FullName, "Film.STRM"),
                RunTimeTicks = TimeSpan.FromSeconds(55).Ticks };
            using var provider = PreviewServices(video, dir.FullName);
            var manager = provider.GetRequiredService<ITrickplayManager>();
            var paths = provider.GetRequiredService<IPathManager>();
            string root = paths.GetTrickplayDirectory(video, true);
            string data = paths.GetTrickplayDirectory(video);
            WriteTile(data, "160 - 2x2", 0);
            WriteTile(data, "320 - 1x1", 0);
            WriteTile(root, "160 - 2x2", 0);
            var last = WriteTile(root, "160 - 2x2", 1);
            WriteTile(root, "80 - 4x2", 1); // missing 0.jpg
            WriteTile(root, "200 - 2x2", 0); // wrong JPEG width
            WriteTile(root, "40 - 8x2", 0, "");
            var manifest = await manager.GetTrickplayManifest(video);
            var widths = manifest[video.Id.ToString("N")];
            Assert.Equal(2, widths.Count);
            Assert.Equal(6, widths[160].ThumbnailCount);
            Assert.Equal(90, widths[160].Height);
            Assert.Equal(55000, widths[320].Interval);
            Assert.Equal(3, (await manager.GetTrickplayResolutions(video.Id)).Count);
            Assert.Equal(last, await manager.GetTrickplayTilePathAsync(video, 160, 1, false));
            Assert.Empty(await manager.GetTrickplayTilePathAsync(video, 160, 2, false));
            Assert.Empty(await manager.GetTrickplayTilePathAsync(video, 160, -1, true));
            var hls = await manager.GetHlsPlaylist(video.Id, 160, "a&b");
            Assert.Contains("#EXTINF:40,", hls);
            Assert.Contains("#EXTINF:20,", hls);
            Assert.Contains($"1.jpg?MediaSourceId={video.Id:N}&ApiKey=a%26b", hls);
            Assert.DoesNotContain("ApiKey", await manager.GetHlsPlaylist(video.Id, 160, null));
            Assert.Equal("native", await manager.GetHlsPlaylist(video.Id, 640, null));
            File.Delete(last);
            Assert.Empty(await manager.GetTrickplayTilePathAsync(video, 160, 1, false));
            video.RunTimeTicks = null;
            Assert.Equal(4, (await manager.GetTrickplayResolutions(video.Id))[160].ThumbnailCount);
            video.Path = Path.ChangeExtension(video.Path, ".mkv");
            Assert.Equal("native.jpg", await manager.GetTrickplayTilePathAsync(video, 160, 0, true));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Fact]
    public async Task TrickplayRejectsLayoutReplacedByLinkWhileCached()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symlinks may require elevated permissions on Windows.

        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var video = new PreviewVideo { Id = Guid.NewGuid(), Path = Path.Combine(dir.FullName, "Film.strm") };
            using var provider = PreviewServices(video, dir.FullName);
            var manager = provider.GetRequiredService<ITrickplayManager>();
            string root = Path.ChangeExtension(video.Path, ".trickplay");
            var sheet = WriteTile(root, "160 - 2x2", 0);
            Assert.Equal(sheet, await manager.GetTrickplayTilePathAsync(video, 160, 0, false));

            var layout = Path.GetDirectoryName(sheet);
            var other = Path.Combine(dir.FullName, "other");
            Directory.Move(layout, other);
            Directory.CreateSymbolicLink(layout, other);
            Assert.Empty(await manager.GetTrickplayTilePathAsync(video, 160, 0, false));
            video.RunTimeTicks = 100; // Force a fresh layout scan.
            Assert.Empty(await manager.GetTrickplayManifest(video));
        }
        finally
        {
            dir.Delete(true);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TrickplayMigratesOnlyForSameNameReplacementAndPreservesExistingTiles(bool internalFirst)
    {
        var dir = Directory.CreateTempSubdirectory();
        try
        {
            var old = new Video { Id = Guid.NewGuid(), Path = Path.Combine(dir.FullName, "Film.mkv") };
            var replacement = new Video { Id = Guid.NewGuid(), Path = Path.ChangeExtension(old.Path, ".STRM") };
            using var provider = PreviewServices(replacement, dir.FullName);
            var paths = provider.GetRequiredService<IPathManager>();
            string oldData = paths.GetTrickplayDirectory(old);
            string newData = paths.GetTrickplayDirectory(replacement);
            string sidecar = paths.GetTrickplayDirectory(old, true);
            WriteTile(oldData, "160 - 2x2", 0, "original");
            WriteTile(oldData, "160 - 2x2", 1);
            WriteTile(oldData, "320 - 1x1", 0);
            var existing = WriteTile(newData, "160 - 2x2", 0, "keep");
            File.WriteAllText(Path.ChangeExtension(old.Path, ".other.strm"), "unrelated");
            Assert.Contains(sidecar, paths.GetExtractedDataPaths(old));
            File.WriteAllText(old.Path, "still present");
            File.WriteAllText(replacement.Path, "https://example.invalid/film.mkv");
            Assert.Contains(sidecar, paths.GetExtractedDataPaths(old));
            Assert.False(File.Exists(Path.Combine(newData, "160 - 2x2", "1.jpg")));
            File.Delete(old.Path);
            if (internalFirst)
                Assert.Equal(oldData, paths.GetTrickplayDirectory(old));
            Assert.DoesNotContain(sidecar, paths.GetExtractedDataPaths(old));
            Assert.Equal("keep", File.ReadAllText(existing));
            Assert.True(File.Exists(Path.Combine(newData, "160 - 2x2", "1.jpg")));
            Assert.True(File.Exists(Path.Combine(newData, "320 - 1x1", "0.jpg")));
            Assert.Equal(new[] { "subtitles" }, paths.GetExtractedDataPaths(replacement));
            File.Delete(replacement.Path);
            Assert.Contains(newData, paths.GetExtractedDataPaths(replacement));
        }
        finally
        {
            dir.Delete(true);
        }
    }
}
