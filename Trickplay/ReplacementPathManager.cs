#nullable enable

using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using Microsoft.Extensions.Logging;

namespace StrmTool.Trickplay;

internal sealed class ReplacementPathManager(IPathManager inner, Func<string, Type, Guid> getItemId,
    ILogger<ReplacementPathManager> logger) : IPathManager
{
    private readonly object _migrationLock = new();

    // LibraryManager deletes the old internal root directly, before asking for extracted data paths.
    public string GetTrickplayDirectory(BaseItem item, bool saveWithMedia = false)
    {
        var root = inner.GetTrickplayDirectory(item, saveWithMedia);
        if (!saveWithMedia && !StrmMediaInfoService.IsStrmFile(item.Path) && Directory.Exists(root)
            && FindStrm(item) is { } replacement)
        {
            MoveInternalTiles(item, replacement, root);
        }

        return root;
    }

    public IReadOnlyList<string> GetExtractedDataPaths(BaseItem item)
    {
        var paths = inner.GetExtractedDataPaths(item);
        var replacement = FindStrm(item);
        if (replacement is null)
        {
            return paths;
        }

        var internalRoot = inner.GetTrickplayDirectory(item);
        var isStrm = StrmMediaInfoService.IsStrmFile(item.Path);
        if (!isStrm && Directory.Exists(internalRoot))
        {
            MoveInternalTiles(item, replacement, internalRoot);
        }

        // ExternalDataManager also prunes extracted files on an mtime change of the STRM itself.
        var sidecar = inner.GetTrickplayDirectory(item, true);
        return paths.Where(path => path != sidecar && (!isStrm || path != internalRoot)).ToArray();
    }

    private static string? FindStrm(BaseItem item)
    {
        if (item is not Video || item.Path is not { } path || !Path.IsPathFullyQualified(path))
        {
            return null;
        }

        if (StrmMediaInfoService.IsStrmFile(path))
        {
            return File.Exists(path) ? path : null;
        }

        if (File.Exists(path) || Directory.Exists(path))
        {
            return null;
        }

        var replacement = Path.ChangeExtension(path, ".strm");
        if (File.Exists(replacement))
        {
            return replacement;
        }

        // On case-sensitive filesystems the extension may be e.g. .STRM. Compare the stem literally.
        var parent = Path.GetDirectoryName(path);
        if (parent is null || !Directory.Exists(parent))
        {
            return null;
        }

        var stem = Path.GetFileNameWithoutExtension(path);
        try
        {
            return Directory.EnumerateFiles(parent, "*.strm", new EnumerationOptions { MatchCasing = MatchCasing.CaseInsensitive })
                .FirstOrDefault(candidate => Path.GetFileNameWithoutExtension(candidate) == stem);
        }
        catch (DirectoryNotFoundException)
        {
            return null;
        }
    }

    private void MoveInternalTiles(BaseItem item, string replacement, string source)
    {
        // Use the same path/type identity as Jellyfin's resolver, even before the new item is indexed.
        var target = new Video { Id = getItemId(replacement, item.GetType()), Path = replacement };
        var destination = inner.GetTrickplayDirectory(target);
        lock (_migrationLock)
        {
            if (!Directory.Exists(source) || source == destination)
            {
                return;
            }

            if (new DirectoryInfo(source).LinkTarget is not null || new DirectoryInfo(destination).LinkTarget is not null)
            {
                throw new IOException($"Cannot migrate linked trickplay directories at {source} or {destination}.");
            }

            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            if (!Directory.Exists(destination))
            {
                Directory.Move(source, destination);
            }
            else
            {
                // The STRM may already have tiles. Fill gaps without overwriting its existing files.
                foreach (var layout in Directory.EnumerateDirectories(source))
                {
                    var targetLayout = Path.Combine(destination, Path.GetFileName(layout));
                    if (new DirectoryInfo(targetLayout).LinkTarget is not null || new DirectoryInfo(layout).LinkTarget is not null)
                    {
                        throw new IOException($"Cannot merge linked trickplay directories at {targetLayout}.");
                    }

                    if (!Directory.Exists(targetLayout))
                    {
                        Directory.Move(layout, targetLayout);
                        continue;
                    }

                    foreach (var sheet in Directory.EnumerateFiles(layout, "*.jpg"))
                    {
                        var targetSheet = Path.Combine(targetLayout, Path.GetFileName(sheet));
                        if (!File.Exists(targetSheet))
                        {
                            File.Move(sheet, targetSheet);
                        }
                    }
                }
            }

            logger.LogInformation("Preserved internal trickplay for {Replacement}", replacement);
        }
    }

    public string? GetSubtitlePath(string mediaSourceId, int streamIndex, string extension)
        => inner.GetSubtitlePath(mediaSourceId, streamIndex, extension);

    public string? GetSubtitleFolderPath(string mediaSourceId) => inner.GetSubtitleFolderPath(mediaSourceId);

    public string? GetAttachmentPath(string mediaSourceId, string fileName) => inner.GetAttachmentPath(mediaSourceId, fileName);

    public string? GetAttachmentFolderPath(string mediaSourceId) => inner.GetAttachmentFolderPath(mediaSourceId);

    public string GetChapterImageFolderPath(BaseItem item) => inner.GetChapterImageFolderPath(item);

    public string GetChapterImagePath(BaseItem item, long chapterPositionTicks) => inner.GetChapterImagePath(item, chapterPositionTicks);
}
