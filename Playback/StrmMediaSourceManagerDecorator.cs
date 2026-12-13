using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Database.Implementations.Entities;
using MediaBrowser.Controller.Entities;
using MediaBrowser.Controller.Library;
using MediaBrowser.Controller.LiveTv;
using MediaBrowser.Controller.Persistence;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.Logging;

namespace StrmTool
{
    /// <summary>
    /// IMediaSourceManager 装饰器：
    /// 1. 为 .strm 封装的 Audio（及其他未被替换路径的 .strm 条目）将 MediaSourceInfo.Path/Protocol/IsRemote 替换为真实目标地址；
    /// 2. 当 .strm 音视频目标未变、时长和主媒体流有效时，跳过起播阶段重复触发的 FullRefresh 远程探测。
    /// </summary>
    public class StrmMediaSourceManagerDecorator : IMediaSourceManager, IDisposable
    {
        private const int MaxCachedTargets = 4096;

        private readonly IMediaSourceManager _inner;
        private readonly ILogger _logger;
        private readonly bool _ownsInner;
        private readonly Func<PluginConfiguration> _getConfig;
        private readonly ConcurrentDictionary<string, TargetEntry> _resolvedTargets;

        public StrmMediaSourceManagerDecorator(IMediaSourceManager inner, ILogger logger, bool ownsInner = true,
            Func<PluginConfiguration> getConfig = null)
        {
            _inner = inner ?? throw new ArgumentNullException(nameof(inner));
            _logger = logger;
            _ownsInner = ownsInner;
            _getConfig = getConfig ?? (() => PluginConfigurationProvider.GetCurrent());
            _resolvedTargets = new ConcurrentDictionary<string, TargetEntry>(StrmPathHelper.PathComparer);
        }

        private readonly record struct TargetEntry(DateTime LastWriteTimeUtc, long Length, string Target);

        public void AddParts(IEnumerable<IMediaSourceProvider> providers)
        {
            _inner.AddParts(providers);
        }

        public IReadOnlyList<MediaStream> GetMediaStreams(Guid itemId)
        {
            return _inner.GetMediaStreams(itemId);
        }

        public IReadOnlyList<MediaStream> GetMediaStreams(MediaStreamQuery query)
        {
            return _inner.GetMediaStreams(query);
        }

        public IReadOnlyList<MediaAttachment> GetMediaAttachments(Guid itemId)
        {
            return _inner.GetMediaAttachments(itemId);
        }

        public IReadOnlyList<MediaAttachment> GetMediaAttachments(MediaAttachmentQuery query)
        {
            return _inner.GetMediaAttachments(query);
        }

        public async Task<IReadOnlyList<MediaSourceInfo>> GetPlaybackMediaSources(
            BaseItem item,
            User user,
            bool allowMediaProbe,
            bool enablePathSubstitution,
            CancellationToken cancellationToken)
        {
            if (StrmMediaInfoService.IsStrmFile(item?.Path))
            {
                // 复用域名检查读到的目标。即使文件长度和修改时间未变，链接也可能已经更换。
                if (!CanUseStrmFile(item.Path, item.ShortcutPath, out var target))
                    return Array.Empty<MediaSourceInfo>();

                if (allowMediaProbe && CanSkipPlaybackProbe(item, target))
                    allowMediaProbe = false;
            }

            var sources = await _inner.GetPlaybackMediaSources(
                item,
                user,
                allowMediaProbe,
                enablePathSubstitution,
                cancellationToken).ConfigureAwait(false);
            return PrepareSources(item, sources);
        }

        public IReadOnlyList<MediaSourceInfo> GetStaticMediaSources(BaseItem item, bool enablePathSubstitution, User user = null)
        {
            if (!CanUseStrmItem(item))
                return Array.Empty<MediaSourceInfo>();

            var sources = _inner.GetStaticMediaSources(item, enablePathSubstitution, user);
            return PrepareSources(item, sources);
        }

        public async Task<MediaSourceInfo> GetMediaSource(
            BaseItem item,
            string mediaSourceId,
            string liveStreamId,
            bool enablePathSubstitution,
            CancellationToken cancellationToken)
        {
            if (!CanUseStrmItem(item))
                return null;

            var source = await _inner.GetMediaSource(
                item,
                mediaSourceId,
                liveStreamId,
                enablePathSubstitution,
                cancellationToken).ConfigureAwait(false);
            if (source != null)
            {
                RewriteStrmMediaSource(item, source);
            }

            return IsSourceAllowed(item, source) ? source : null;
        }

        public Task<LiveStreamResponse> OpenLiveStream(LiveStreamRequest request, CancellationToken cancellationToken)
        {
            return _inner.OpenLiveStream(request, cancellationToken);
        }

        public Task<Tuple<LiveStreamResponse, IDirectStreamProvider>> OpenLiveStreamInternal(
            LiveStreamRequest request,
            CancellationToken cancellationToken)
        {
            return _inner.OpenLiveStreamInternal(request, cancellationToken);
        }

        public Task<MediaSourceInfo> GetLiveStream(string id, CancellationToken cancellationToken)
        {
            return _inner.GetLiveStream(id, cancellationToken);
        }

        public Task<Tuple<MediaSourceInfo, IDirectStreamProvider>> GetLiveStreamWithDirectStreamProvider(
            string id,
            CancellationToken cancellationToken)
        {
            return _inner.GetLiveStreamWithDirectStreamProvider(id, cancellationToken);
        }

        public ILiveStream GetLiveStreamInfo(string id)
        {
            return _inner.GetLiveStreamInfo(id);
        }

        public ILiveStream GetLiveStreamInfoByUniqueId(string uniqueId)
        {
            return _inner.GetLiveStreamInfoByUniqueId(uniqueId);
        }

        public Task<IReadOnlyList<MediaSourceInfo>> GetRecordingStreamMediaSources(
            ActiveRecordingInfo info,
            CancellationToken cancellationToken)
        {
            return _inner.GetRecordingStreamMediaSources(info, cancellationToken);
        }

        public Task CloseLiveStream(string id)
        {
            return _inner.CloseLiveStream(id);
        }

        public Task<MediaSourceInfo> GetLiveStreamMediaInfo(string id, CancellationToken cancellationToken)
        {
            return _inner.GetLiveStreamMediaInfo(id, cancellationToken);
        }

        public bool SupportsDirectStream(string path, MediaProtocol protocol)
        {
            return _inner.SupportsDirectStream(path, protocol);
        }

        public MediaProtocol GetPathProtocol(string path)
        {
            return _inner.GetPathProtocol(path);
        }

        public void SetDefaultAudioAndSubtitleStreamIndices(BaseItem item, MediaSourceInfo source, User user)
        {
            _inner.SetDefaultAudioAndSubtitleStreamIndices(item, source, user);
        }

        public Task AddMediaInfoWithProbe(
            MediaSourceInfo mediaSource,
            bool isAudio,
            string cacheKey,
            bool addProbeDelay,
            bool isLiveStream,
            CancellationToken cancellationToken)
        {
            if (StrmMediaInfoService.IsStrmFile(mediaSource?.Path) &&
                !CanUseStrmFile(mediaSource.Path, null, out _))
                return Task.CompletedTask;

            return _inner.AddMediaInfoWithProbe(mediaSource, isAudio, cacheKey, addProbeDelay, isLiveStream, cancellationToken);
        }

        // 参考 Jellyfin-FastSTRM 的起播判定。不要在比较前用磁盘目标回填 ShortcutPath，
        // 否则旧媒体流可能被误认为属于刚换过的链接。
        private bool CanSkipPlaybackProbe(BaseItem item, string target)
        {
            if (item.RunTimeTicks is not > 0 ||
                item.MediaType is not (MediaType.Video or MediaType.Audio) ||
                string.IsNullOrWhiteSpace(item.ShortcutPath))
                return false;

            // 关闭域名限制时尚未读盘，仍须核对目标。
            target ??= StrmPathHelper.ReadStrmTargetPath(item.Path, _logger);
            if (!string.Equals(target, item.ShortcutPath, StringComparison.Ordinal))
                return false;

            var primaryType = item.MediaType == MediaType.Video ? MediaStreamType.Video : MediaStreamType.Audio;
            try
            {
                return _inner.GetMediaStreams(item.Id)?.Any(s => s.Type == primaryType && !s.IsExternal) == true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _logger?.LogDebug(ex, "Failed to check existing media streams for {Path}", item.Path);
                return false;
            }
        }

        private bool CanUseStrmItem(BaseItem item) =>
            !StrmMediaInfoService.IsStrmFile(item?.Path) || CanUseStrmFile(item.Path, item.ShortcutPath, out _);

        private bool CanUseStrmFile(string path, string shortcut, out string target)
        {
            target = null;
            var config = _getConfig();
            if (!config.RestrictStrmDomains)
                return true;

            // Check both inputs before delegating. The host can use a saved shortcut
            // or reopen the STRM, especially when a playback probe is requested.
            if (!StrmPathHelper.IsTargetAllowed(path, config) ||
                (!string.IsNullOrWhiteSpace(shortcut) && !StrmPathHelper.IsTargetAllowed(shortcut, config)))
                return false;

            target = StrmPathHelper.ReadStrmTargetPath(path, _logger);
            return StrmPathHelper.IsTargetAllowed(target, config);
        }

        private bool IsSourceAllowed(BaseItem item, MediaSourceInfo source) =>
            !StrmMediaInfoService.IsStrmFile(item?.Path) ||
            StrmPathHelper.IsTargetAllowed(source?.Path, _getConfig());

        private IReadOnlyList<MediaSourceInfo> PrepareSources(BaseItem item, IReadOnlyList<MediaSourceInfo> sources)
        {
            if (!StrmMediaInfoService.IsStrmFile(item?.Path) || sources == null)
                return sources;

            foreach (var source in sources)
                RewriteStrmMediaSource(item, source);

            return sources.Where(source => IsSourceAllowed(item, source)).ToArray();
        }

        internal void RewriteStrmMediaSource(BaseItem item, MediaSourceInfo source)
        {
            if (item == null || source == null)
            {
                return;
            }

            if (source.Type == MediaSourceType.Placeholder || !string.IsNullOrEmpty(source.LiveStreamId))
            {
                return;
            }

            if (!StrmMediaInfoService.IsStrmFile(item.Path) || !StrmMediaInfoService.IsStrmFile(source.Path))
            {
                return;
            }

            var targetPath = ResolveStrmTargetPath(item);
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return;
            }

            var protocol = _inner.GetPathProtocol(targetPath);
            source.Path = targetPath;
            source.Protocol = protocol;
            source.IsRemote = protocol != MediaProtocol.File;

            if (string.IsNullOrWhiteSpace(source.Container) ||
                string.Equals(source.Container, "strm", StringComparison.OrdinalIgnoreCase))
            {
                var inferredContainer = InferContainerFromTargetPath(targetPath);
                if (!string.IsNullOrWhiteSpace(inferredContainer))
                {
                    source.Container = inferredContainer;
                }
            }

            if (!string.IsNullOrEmpty(source.Path))
            {
                source.SupportsDirectStream = _inner.SupportsDirectStream(source.Path, source.Protocol);
            }

            if (item.MediaType == MediaType.Audio &&
                !source.DefaultAudioStreamIndex.HasValue &&
                source.MediaStreams != null)
            {
                var audioStream = source.MediaStreams.FirstOrDefault(s => s.Type == MediaStreamType.Audio);
                if (audioStream != null)
                {
                    source.DefaultAudioStreamIndex = audioStream.Index;
                }
            }
        }

        internal string ResolveStrmTargetPath(BaseItem item)
        {
            if (item == null || !StrmMediaInfoService.IsStrmFile(item.Path))
            {
                return string.Empty;
            }

            // 热路径优先使用内存中的 ShortcutPath，避免每次获取 MediaSources 或渲染列表时同步读盘。
            if (!string.IsNullOrWhiteSpace(item.ShortcutPath))
            {
                var shortcut = item.ShortcutPath.Trim();
                if (!MediaInfoCache.ContainsPathTraversal(shortcut))
                {
                    return shortcut;
                }

                _logger?.LogWarning("Potential path traversal attack detected in ShortcutPath for: {Path}", item.Path);
                return string.Empty;
            }

            var fromFile = ReadStrmTargetWithCache(item.Path);
            if (!string.IsNullOrWhiteSpace(fromFile))
            {
                if (_inner.GetPathProtocol(fromFile) != MediaProtocol.File)
                {
                    item.IsShortcut = true;
                    item.ShortcutPath = fromFile;
                }

                return fromFile;
            }

            return string.Empty;
        }

        /// <summary>
        /// 读取 STRM 目标并按文件最后写入时间/长度缓存，避免本地目标在每次取媒体源时重复读盘。
        /// </summary>
        private string ReadStrmTargetWithCache(string strmPath)
        {
            DateTime lastWriteTimeUtc;
            long length;
            try
            {
                var info = new FileInfo(strmPath);
                if (!info.Exists)
                {
                    return StrmMediaInfoService.ReadStrmTargetPath(strmPath, _logger);
                }

                lastWriteTimeUtc = info.LastWriteTimeUtc;
                length = info.Length;
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException || ex is System.Security.SecurityException)
            {
                return StrmMediaInfoService.ReadStrmTargetPath(strmPath, _logger);
            }

            if (_resolvedTargets.TryGetValue(strmPath, out var cached) &&
                cached.LastWriteTimeUtc == lastWriteTimeUtc &&
                cached.Length == length)
            {
                return cached.Target;
            }

            var target = StrmMediaInfoService.ReadStrmTargetPath(strmPath, _logger);
            if (string.IsNullOrWhiteSpace(target))
            {
                // 空结果既可能是空文件，也可能是共享冲突/权限/网络盘瞬态读取失败。
                // 失败结果若按当前 mtime+length 缓存，文件恢复可读后仍会命中空缓存，因此不缓存。
                _resolvedTargets.TryRemove(strmPath, out _);
                return string.Empty;
            }

            if (_resolvedTargets.Count >= MaxCachedTargets)
            {
                _resolvedTargets.Clear();
            }

            _resolvedTargets[strmPath] = new TargetEntry(lastWriteTimeUtc, length, target);
            return target;
        }

        internal static string InferContainerFromTargetPath(string targetPath)
        {
            if (string.IsNullOrWhiteSpace(targetPath))
            {
                return null;
            }

            var pathPart = targetPath.Trim();
            int queryOrHash = pathPart.IndexOfAny(new[] { '?', '#' });
            if (queryOrHash >= 0)
            {
                pathPart = pathPart.Substring(0, queryOrHash);
            }

            if (Uri.TryCreate(pathPart, UriKind.Absolute, out var uri) && uri.Scheme != Uri.UriSchemeFile)
            {
                pathPart = Uri.UnescapeDataString(uri.AbsolutePath);
            }

            var ext = Path.GetExtension(pathPart)?.TrimStart('.');
            if (string.IsNullOrWhiteSpace(ext) || string.Equals(ext, "strm", StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            return ext.ToLowerInvariant();
        }

        public void Dispose()
        {
            if (_ownsInner && _inner is IDisposable disposable)
            {
                disposable.Dispose();
            }
        }
    }
}
