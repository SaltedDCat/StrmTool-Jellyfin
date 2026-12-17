#nullable enable

using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Configuration;
using MediaBrowser.Controller.Drawing;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.IO;
using Microsoft.Extensions.Caching.Memory;
using Microsoft.Extensions.Logging;

namespace StrmTool.Trickplay;

internal sealed partial class SidecarReader(IImageEncoder encoder, IServerConfigurationManager config,
    IPathManager paths, IMemoryCache cache, ILogger<SidecarReader> logger)
{
    [GeneratedRegex(@"^([1-9][0-9]*) - ([1-9][0-9]*)x([1-9][0-9]*)$")]
    private static partial Regex Layout();

    public IReadOnlyDictionary<int, TileSet> Read(BaseItem? item)
    {
        if (item is not Video || item.Path is not { } path || !Path.IsPathFullyQualified(path)
            || !StrmMediaInfoService.IsStrmFile(path))
        {
            return NoTiles;
        }

        var interval = Math.Max(1000, config.Configuration.TrickplayOptions.Interval);
        var key = (typeof(SidecarReader), item.Id, path, item.RunTimeTicks, interval);
        return cache.GetOrCreate(key, entry =>
        {
            entry.AbsoluteExpirationRelativeToNow = TimeSpan.FromSeconds(30);
            entry.Size = 1;
            var sets = Scan(Path.ChangeExtension(path, ".trickplay"), item, interval);
            foreach (var (width, set) in Scan(paths.GetTrickplayDirectory(item), item, interval))
            {
                sets.TryAdd(width, set);
            }

            return sets;
        })!;
    }

    private static readonly IReadOnlyDictionary<int, TileSet> NoTiles = new Dictionary<int, TileSet>();

    private Dictionary<int, TileSet> Scan(string root, BaseItem item, int interval)
    {
        var sets = new Dictionary<int, TileSet>();
        if (!Directory.Exists(root))
        {
            return sets;
        }

        try
        {
            var directory = new DirectoryInfo(root);
            if (directory.LinkTarget is not null)
            {
                return sets;
            }

            foreach (var dir in directory.EnumerateDirectories().OrderBy(d => d.Name, StringComparer.Ordinal))
            {
                try
                {
                    var set = ReadLayout(dir, item, interval);
                    if (set is not null)
                    {
                        sets.TryAdd(set.Info.Width, set);
                    }
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidDataException or OverflowException)
                {
                    logger.LogDebug(ex, "Skipping unreadable trickplay layout {Directory}", dir.FullName);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Cannot enumerate trickplay directory {Directory}", root);
        }

        return sets;
    }

    private TileSet? ReadLayout(DirectoryInfo dir, BaseItem item, int interval)
    {
        var match = Layout().Match(dir.Name);
        if (!match.Success || dir.LinkTarget is not null || !int.TryParse(match.Groups[1].Value, out var width)
            || !int.TryParse(match.Groups[2].Value, out var columns) || !int.TryParse(match.Groups[3].Value, out var rows))
        {
            return null;
        }

        var files = dir.GetFiles("*.jpg");
        if (files.Length == 0)
        {
            return null;
        }

        long largest = 0;
        foreach (var file in files)
        {
            var name = Path.GetFileNameWithoutExtension(file.Name);
            if (!int.TryParse(name, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index < 0 || index >= files.Length || file.Name != FormattableString.Invariant($"{index}.jpg")
                || file.LinkTarget is not null || file.Length == 0)
            {
                return null;
            }

            largest = Math.Max(largest, file.Length);
        }

        var size = encoder.GetImageSize(Path.Combine(dir.FullName, "0.jpg"));
        if (size.Width != checked(width * columns) || size.Height <= 0 || size.Height % rows != 0)
        {
            return null;
        }

        var perTile = checked(columns * rows);
        var capacity = checked(files.Length * perTile);
        var count = capacity;
        if (item.RunTimeTicks is > 0)
        {
            // The final JPEG includes padding. Prefer the configured extraction interval when
            // it fits the observed number of sheets. Otherwise estimate from the video duration.
            var duration = TimeSpan.FromTicks(item.RunTimeTicks.Value).TotalMilliseconds;
            var minimum = capacity - perTile + 1;
            var expected = Math.Ceiling(duration / interval);
            if (expected < minimum || expected > capacity)
            {
                interval = Math.Max(1, checked((int)Math.Ceiling(duration / capacity)));
            }

            count = (int)Math.Clamp(Math.Ceiling(duration / interval), minimum, capacity);
        }

        return new TileSet(dir.FullName, files.Length, new TrickplayInfo
        {
            ItemId = item.Id, Width = width, Height = size.Height / rows,
            TileWidth = columns, TileHeight = rows, Interval = interval, ThumbnailCount = count,
            Bandwidth = (int)Math.Min(int.MaxValue, Math.Ceiling(largest * 8000d / perTile / interval))
        });
    }
}
