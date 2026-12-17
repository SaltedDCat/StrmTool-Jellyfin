#nullable enable

using System;
using System.Globalization;
using System.IO;
using System.Text;
using Jellyfin.Database.Implementations.Entities;

namespace StrmTool.Trickplay;

internal sealed record TileSet(string Directory, int Sheets, TrickplayInfo Info)
{
    public string TilePath(int index)
    {
        if (index < 0 || index >= Sheets)
        {
            return string.Empty;
        }

        var tile = new FileInfo(Path.Combine(Directory, FormattableString.Invariant($"{index}.jpg")));
        // Recheck the path when serving a cached layout, including both preview directories.
        return tile.Exists && tile.LinkTarget is null && tile.Directory?.LinkTarget is null
            && tile.Directory?.Parent?.LinkTarget is null ? tile.FullName : string.Empty;
    }

    public string Playlist(string? apiKey)
    {
        var culture = CultureInfo.InvariantCulture;
        var capacity = Info.TileWidth * Info.TileHeight;
        var seconds = Info.Interval / 1000m;
        var target = Math.Ceiling(seconds * Math.Min(Info.ThumbnailCount, capacity));
        var query = $"?MediaSourceId={Info.ItemId:N}";
        if (!string.IsNullOrEmpty(apiKey))
        {
            query += "&ApiKey=" + Uri.EscapeDataString(apiKey);
        }

        var playlist = new StringBuilder("#EXTM3U\n#EXT-X-VERSION:7\n");
        playlist.Append(culture, $"#EXT-X-TARGETDURATION:{target}\n");
        playlist.Append("#EXT-X-MEDIA-SEQUENCE:0\n#EXT-X-PLAYLIST-TYPE:VOD\n#EXT-X-IMAGES-ONLY\n");
        for (var i = 0; i < Sheets; i++)
        {
            var frames = Math.Min(capacity, Info.ThumbnailCount - i * capacity);
            playlist.Append(culture, $"#EXTINF:{frames * seconds:0.###},\n");
            playlist.Append(culture, $"#EXT-X-TILES:RESOLUTION={Info.Width}x{Info.Height},LAYOUT={Info.TileWidth}x{Info.TileHeight},DURATION={seconds:0.###}\n");
            playlist.Append(culture, $"{i}.jpg{query}\n");
        }

        return playlist.Append("#EXT-X-ENDLIST\n").ToString();
    }
}
