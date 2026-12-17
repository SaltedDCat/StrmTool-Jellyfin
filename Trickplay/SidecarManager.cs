#nullable enable

using System;
using System.Collections.Generic;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Trickplay;
using MediaBrowser.Model.Configuration;

namespace StrmTool.Trickplay;

internal sealed class SidecarManager(ITrickplayManager inner, SidecarReader reader, Func<Guid, BaseItem?> findItem)
    : ITrickplayManager
{
    public async Task<Dictionary<string, Dictionary<int, TrickplayInfo>>> GetTrickplayManifest(BaseItem item)
    {
        var manifest = await inner.GetTrickplayManifest(item).ConfigureAwait(false);
        if (item is not Video video)
        {
            return manifest;
        }

        IReadOnlyList<Video> versions = video.PrimaryVersionId.HasValue || video.LinkedAlternateVersions.Length > 0 || video.HasLocalAlternateVersions
            ? video.GetAllVersions() : [video];
        foreach (var version in versions)
        {
            var sets = reader.Read(version);
            if (sets.Count == 0)
            {
                continue;
            }

            var key = version.Id.ToString("N");
            if (!manifest.TryGetValue(key, out var widths))
            {
                widths = [];
                manifest[key] = widths;
            }

            Merge(widths, sets);
        }

        return manifest;
    }

    public async Task<Dictionary<int, TrickplayInfo>> GetTrickplayResolutions(Guid itemId)
    {
        var widths = await inner.GetTrickplayResolutions(itemId).ConfigureAwait(false);
        Merge(widths, reader.Read(findItem(itemId)));
        return widths;
    }

    private static void Merge(Dictionary<int, TrickplayInfo> widths, IReadOnlyDictionary<int, TileSet> sets)
    {
        foreach (var (width, set) in sets)
        {
            widths[width] = set.Info;
        }
    }

    public Task<string?> GetHlsPlaylist(Guid itemId, int width, string? apiKey)
        => reader.Read(findItem(itemId)).TryGetValue(width, out var set)
            ? Task.FromResult<string?>(set.Playlist(apiKey))
            : inner.GetHlsPlaylist(itemId, width, apiKey);

    public Task<string> GetTrickplayTilePathAsync(BaseItem item, int width, int index, bool saveWithMedia)
        => reader.Read(item).TryGetValue(width, out var set)
            ? Task.FromResult(set.TilePath(index))
            : inner.GetTrickplayTilePathAsync(item, width, index, saveWithMedia);

    public Task RefreshTrickplayDataAsync(Video video, bool replace, LibraryOptions libraryOptions, CancellationToken cancellationToken)
        => inner.RefreshTrickplayDataAsync(video, replace, libraryOptions, cancellationToken);

    public TrickplayInfo CreateTiles(IReadOnlyList<string> images, int width, TrickplayOptions options, string outputDir)
        => inner.CreateTiles(images, width, options, outputDir);

    public Task<IReadOnlyList<TrickplayInfo>> GetTrickplayItemsAsync(int limit, int offset)
        => inner.GetTrickplayItemsAsync(limit, offset);

    public Task SaveTrickplayInfo(TrickplayInfo info) => inner.SaveTrickplayInfo(info);

    public Task DeleteTrickplayDataAsync(Guid itemId, CancellationToken cancellationToken)
        => inner.DeleteTrickplayDataAsync(itemId, cancellationToken);

    public string GetTrickplayDirectory(BaseItem item, int tileWidth, int tileHeight, int width, bool saveWithMedia = false)
        => inner.GetTrickplayDirectory(item, tileWidth, tileHeight, width, saveWithMedia);

    public Task MoveGeneratedTrickplayDataAsync(Video video, LibraryOptions libraryOptions, CancellationToken cancellationToken)
        => inner.MoveGeneratedTrickplayDataAsync(video, libraryOptions, cancellationToken);
}
