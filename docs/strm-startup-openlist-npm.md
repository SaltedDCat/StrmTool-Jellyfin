# 加速 Jellyfin 播放 OpenList STRM：StrmTool 与 NPM 302 缓存

适用于 Jellyfin 通过 OpenList 的 `/d/` 地址访问 115 网盘、OpenList 前面使用 Nginx Proxy Manager（下文简称 NPM）的部署。示例基于 Jellyfin 12.1.0、[本仓库 StrmTool v2.6.9](https://github.com/SaltedDCat/StrmTool-Jellyfin/releases/tag/v2.6.9) 和 OpenList v4.2.10。

先看浏览器网络面板中哪一步慢，再选择对应的配置。两项优化可以独立使用。

| 现象 | 原因与处理 |
| --- | --- |
| 点击播放后，`POST /Items/…/PlaybackInfo` 需要数秒，媒体库已有时长和轨道 | 配置 StrmTool，让 Jellyfin 复用已入库的媒体流信息，跳过重复的远程 FFprobe 探测。 |
| 播放列表很快返回，HLS 初始化分片 `-1.mp4` 仍等数秒，同一文件的多个 Range 请求各自收到 302 | 在 NPM 短期复用同一下载地址的 302 响应，减少 FFmpeg 反复向 OpenList 请求直链的次数。 |
| OpenList 直接返回 200 或 206，或客户端直接访问其他媒体地址 | 本文的 302 缓存规则不会命中。先确认下载模式、实际请求路径和客户端播放方式。 |

## 1. 配置 StrmTool 的起播免重复探测

本仓库已经参考 [Jellyfin-FastSTRM](https://github.com/mmyysnd/Jellyfin-FastSTRM) 实现了音视频起播判定。**安装本仓库的插件即可，无需再装独立 FastSTRM，也无需寻找单独的 FastSTRM 开关。** 如果已有其他接管 `IMediaSourceManager` 的插件，建议先单独验证 StrmTool，避免叠加处理。

1. 在 Jellyfin 控制台的插件存储库中添加 `https://raw.githubusercontent.com/SaltedDCat/StrmTool-Jellyfin/main/manifest.json`，从目录安装与服务端匹配的 StrmTool，重启 Jellyfin，确认插件显示 `Active`。手动安装见 [README](../README.md)。
2. 打开 **控制台 → 插件 → StrmTool → STRM 媒体源**。保留域名限制，在「允许的域名」中逐行填写 STRM 初始地址的完整主机名，例如 `media.example.com`。省略协议、端口和路径。默认空名单会拦截远程目标。已保存的旧目标也会参与检查，换域名时请同步核对。后续 CDN 重定向由媒体引擎处理。
3. 建议保留「启用媒体信息本地缓存」及「校验 STRM 内容指纹」，日常关闭两个强制刷新选项。新入库条目可启用自动提取。若网盘限流，先把最大并发提取数降至 1，按需增加提取延迟。修改最大并发数后重启 Jellyfin。
4. 已有时长和内嵌主流的条目可直接验证。缺少信息时，在 **控制台 → 计划任务 → StrmTool** 按需运行「提取Strm媒体信息」。该任务会扫描媒体库，建议低峰期运行。已有缓存的迁移场景可先运行「从缓存恢复Strm媒体信息」。

### 起播时怎样决定是否探测

Jellyfin 12.1 的 [MediaInfoHelper](https://github.com/jellyfin/jellyfin/blob/v12.1/Jellyfin.Api/Helpers/MediaInfoHelper.cs#L138-L157) 允许远程探测，[MediaSourceManager](https://github.com/jellyfin/jellyfin/blob/v12.1/Emby.Server.Implementations/Library/MediaSourceManager.cs#L177-L198) 会对符合条件的 `.strm` 执行完整刷新，即使已存在媒体流。

本仓库通过 [PluginServiceRegistrator](../Playback/PluginServiceRegistrator.cs) 装饰 `IMediaSourceManager`。[GetPlaybackMediaSources 和 CanSkipPlaybackProbe](../Playback/StrmMediaSourceManagerDecorator.cs) 先执行域名检查，通过后再判断以下条件。

- 条目为视频或音频 STRM，`RunTimeTicks > 0`，库内 `ShortcutPath` 非空。
- [读取 STRM](../Services/StrmPathHelper.cs) 的首个非空、非注释目标，与库内 `ShortcutPath` 按 `Ordinal` 完全相同。比较发生在回填目标之前。URL 中的签名或编码变化也可能触发重新探测。
- 视频至少有一条内嵌视频流，音频至少有一条内嵌音频流。仅有外挂流无法满足条件。

满足条件时，插件将本次调用的 `allowMediaProbe` 设为 `false`，将播放方案协商交还 Jellyfin。换链、缺少信息或查询流失败时保留原生探测。域名检查失败时拒绝该媒体源。媒体信息缓存文件和内容指纹用于提取与恢复，起播判定直接检查库中记录及当前 STRM 目标。若同一 URL 背后的文件内容被替换，请主动刷新对应媒体信息。

## 2. 为什么还要缓存 302

转码或重新封装时，[HLS 初始化请求](https://github.com/jellyfin/jellyfin/blob/v12.1/Jellyfin.Api/Controllers/DynamicHlsController.cs#L1474-L1519) 仍可能启动 FFmpeg。某些 MKV 的元数据分布在文件头和尾部。一次输入初始化就可能出现以下访问顺序。

```text
文件头       → OpenList /d/ → 302 → CDN 206
文件尾       → OpenList /d/ → 302 → CDN 206
回到开头附近 → OpenList /d/ → 302 → CDN 206
```

一次独立对照中，FFprobe 只读取约 149 KiB，执行两次 Seek。通过 OpenList 探测耗时 6.22 秒，预先解析一次直链再探测共 2.85 秒，其中直接探测 CDN 用了 1.49 秒。两次 Seek 均发生在 `avformat_find_stream_info` 之前。遇到这种日志，优先检查反复获取直链的耗时。

NPM 可以让后两次请求复用首次返回的 302。客户端仍将各自的 Range 发给 CDN，视频数据由 CDN 直接传输。不同进程只要请求地址、来源、UA 等缓存条件一致，也能共用缓存。

## 3. NPM 配置前提

> **只在能可靠识别 Jellyfin 的受控入口启用。** 以下配置在 NPM 内覆盖 OpenList 对响应缓存的限制。命中时 OpenList 不会重新鉴权，撤销授权或换链后，旧地址仍可能在 60 秒内被返回。若来源经过多人共用的 NAT、CDN 或前置代理，请先为 Jellyfin 建立独立受控入口，或仅使用第 1 节。

- 示例限定 HTTPS、GET、指定直连来源、无 Cookie 和 Authorization、仅含永久 `sign` 参数的请求。仅保存指向 `https://*.115cdn.net/` 的 302。短期签名、额外查询参数及其他网盘默认旁路。请按实际服务端和下载链接有效期评估 60 秒 TTL。
- `192.0.2.10` 为文档占位地址。先保持它不变，以旁路模式记录 NPM 实际看到的 `peer`。`peer` 取自 `$realip_remote_addr`，表示直接连接 NPM 的对端。FFprobe 输出中的连接目标 IP 指向代理端。
- 缓存键保留原始请求路径和完整签名、主机名、来源及 User-Agent，刻意省略 Range。缓存文件含敏感下载地址，应限制目录访问和备份范围。诊断日志省略 URL、签名、Location 和 Cookie。分享日志前仍需遮盖 IP、域名、设备标识和其他凭据。
- 先备份现有 NPM 主机配置。确认 `/data` 持久化、NPM 支持 [自定义配置文件](https://nginxproxymanager.com/advanced-config/#custom-nginx-configurations)，并能写入 `/var/lib/nginx/cache/`。以下命令在 **NPM 容器** 内执行。

## 4. 写入配置并启用

### 4.1 创建缓存区和位置配置

整段复制执行。脚本为已有 `http_top.conf` 留备份，仅追加一个带标记的 include。两个专用文件若已存在，脚本会停止，避免覆盖已有配置。

```sh
(
set -eu
D=/data/nginx/custom
mkdir -p "$D"
cd "$D"
for f in strm302-http.conf strm302-location.conf; do
    if [ -e "$f" ]; then
        echo "$f 已存在，请先核对原配置" >&2
        exit 1
    fi
done
if [ -f http_top.conf ]; then
    if grep -q 'strm302-http.conf' http_top.conf; then
        echo "已有缓存引用，请先核对 http_top.conf" >&2
        exit 1
    fi
    cp -p http_top.conf "http_top.conf.bak.$(date +%Y%m%d%H%M%S)"
fi

cat > strm302-http.conf <<'NGINX'
proxy_cache_path /var/lib/nginx/cache/strm302
    levels=1:2 keys_zone=strm302:4m max_size=64m
    inactive=5m use_temp_path=off;

map $realip_remote_addr $ol_jellyfin_client {
    default 0;
    192.0.2.10 1;
}

map "$scheme:$request_method:$http_authorization:$http_cookie" $ol_request_skip {
    default 1;
    "https:GET::" 0;
}

map $args $ol_sign_skip {
    default 1;
    ~^sign=[A-Za-z0-9_-]+(=|%3[Dd])?(:|%3[Aa])0$ 0;
}

map "$ol_jellyfin_client:$ol_request_skip:$ol_sign_skip" $ol_cache_skip {
    default 1;
    "1:0:0" 0;
}

map "$upstream_status:$upstream_http_location" $ol_response_skip {
    default 1;
    ~*^302:https://([a-z0-9-]+\.)+115cdn\.net/ 0;
}

log_format strm302
    '$time_local peer=$realip_remote_addr status=$status '
    'cache=$upstream_cache_status skip=$ol_cache_skip '
    'ip_ok=$ol_jellyfin_client request_skip=$ol_request_skip '
    'sign_skip=$ol_sign_skip response_skip=$ol_response_skip '
    'time=$request_time upstream=$upstream_response_time';
NGINX

cat > strm302-location.conf <<'NGINX'
proxy_cache strm302;
proxy_cache_key "$scheme|$host|$realip_remote_addr|$remote_addr|$request_uri|$http_user_agent";
proxy_cache_valid 302 60s;
proxy_ignore_headers Cache-Control Expires X-Accel-Expires;
proxy_cache_bypass $ol_cache_skip;
proxy_no_cache $ol_cache_skip $ol_response_skip;
proxy_cache_lock on;
proxy_cache_lock_timeout 10s;
proxy_cache_lock_age 10s;
proxy_cache_use_stale off;
proxy_cache_background_update off;
proxy_buffering on;

proxy_set_header Range $http_range;
proxy_set_header If-Range $http_if_range;

add_header X-OpenList-Cache $upstream_cache_status always;
add_header X-OpenList-Cache-Skip $ol_cache_skip always;
access_log /data/logs/strm302.log strm302;
NGINX

printf '\n%s\n' 'include /data/nginx/custom/strm302-http.conf; # strm302-managed' >> http_top.conf
if nginx -t; then
    nginx -s reload
else
    sed -i '/# strm302-managed$/d' http_top.conf
    echo "语法检查失败，已撤回新增的全局引用，请检查上方错误" >&2
    exit 1
fi
)
```

`proxy_cache_valid` 控制 302 的有效期。`inactive` 控制长时间未使用的文件清理。这里保留 Nginx 默认的 `Set-Cookie` 和 `Vary` 处理，并显式转发 `Range`、`If-Range`，详见 [Nginx 代理缓存文档](https://nginx.org/en/docs/http/ngx_http_proxy_module.html#proxy_cache_valid)。

### 4.2 将规则挂到 OpenList 的下载路径

在 NPM 的 **Hosts → Proxy Hosts → OpenList 主机 → Edit → Custom Locations** 中添加或编辑 `/d/`。Scheme、后端主机、端口沿用原 OpenList 设置，后端主机栏只填主机名或 IP。保留访问控制和必要的自定义鉴权，核对已有 `/d/`、Cache Assets、请求头和代理缓冲设置，避免重复定义或覆盖继承规则。

打开该位置的齿轮配置框，加入下面一行。外层 `location` 和 `proxy_pass` 由 [NPM 模板](https://github.com/NginxProxyManager/nginx-proxy-manager/blob/develop/backend/templates/_location.conf) 生成。

```nginx
include /data/nginx/custom/strm302-location.conf;
```

保存后检查 NPM 主机在线，并在容器内执行以下命令。这次检查会覆盖刚挂载的 location 配置。

```sh
nginx -t && nginx -s reload
tail -f /data/logs/strm302.log
```

用 Jellyfin 播放一个测试条目，记录 `peer=`。初始应看到 `cache=BYPASS skip=1 ip_ok=0`。按 Ctrl+C 停止跟踪。若没有记录，先检查 STRM 请求是否经过该 NPM 主机的 `/d/`，以及该位置是否被其他规则覆盖。

### 4.3 只启用已确认的 Jellyfin 来源

以下命令适用于固定 IPv4。将第一行示例值改为刚才确认的 Jellyfin 专用来源。若 `peer` 是共享网关，保持旁路并先隔离来源。

```sh
JELLYFIN_IP=192.0.2.20
(
set -eu
cd /data/nginx/custom
f=strm302-http.conf
backup="$f.bak.$(date +%Y%m%d%H%M%S)"
cp -p "$f" "$backup"
sed -i "s/^    192\.0\.2\.10 1;/    $JELLYFIN_IP 1;/" "$f"
grep -F "    $JELLYFIN_IP 1;" "$f"
if nginx -t; then
    nginx -s reload
else
    cp -p "$backup" "$f"
    exit 1
fi
)
```

## 5. 验证缓存和起播时间

在 NPM 端观察 `tail -f /data/logs/strm302.log`。在 Jellyfin 容器中用 Bash 和 curl 对一条自有的、可正常播放的 115 STRM 地址发送三个不同的 Range 请求。输入的是 STRM 中的 OpenList HTTPS 地址。避免开启 shell 跟踪。以下命令隐藏输入，只打印状态和耗时，不跟随重定向。

```bash
(
set +x
read -r -s -p 'OpenList HTTPS URL: ' url
printf '\n'
for offset in 0 65536 8192; do
    printf 'offset=%s\n' "$offset"
    curl -sS --max-time 15 --max-filesize 65536 --proto '=https' -A 'STRM-Cache-Check/1.0' \
        -H "Range: bytes=$offset-$offset" -D - -o /dev/null \
        -w 'total=%{time_total}s\n' "$url" |
        grep -Ei '^(HTTP/|X-OpenList-Cache(-Skip)?:|total=)'
done
)
```

同一缓存键首次预期 `MISS → HIT → HIT`，60 秒内再次请求通常为三次 `HIT`。curl 示例使用独立 UA，播放器会建立自己的缓存记录。实际播放时应同时检查 NPM 日志和浏览器的 `PlaybackInfo`、`-1.mp4`、`playing` 时间。对同一集从头播放，分别记录缓存过期后的第一次及 60 秒内的第二次。保持音轨、字幕和转码方案一致。

| 观察结果 | 排查方向 |
| --- | --- |
| `BYPASS`、`ip_ok=0` | 检查直连来源、容器 NAT 和白名单，确认重载成功。 |
| `request_skip=1` | 检查 HTTPS、GET、Authorization 或 Cookie。`curl -I` 发出 HEAD，会旁路。 |
| `sign_skip=1` | 检查原始查询串是否只有 `sign`。Base64 末尾的等号常编码为 `%3D`，加上 `%3A0` 就是 `%3D%3A0`。上面的规则已兼容这种写法。 |
| 连续 `MISS` | 检查回源时 `response_skip`、实际 CDN 域名、UA、签名变化、`Set-Cookie`、`Vary` 和缓存目录权限。 |
| `HIT` 且 `response_skip=1` | 命中时没有新的上游响应，按 `cache=HIT` 和 `upstream=-` 判断即可。 |
| `HIT` 后 CDN 返回 403 | CDN 由播放器直接访问，NPM 看不到这次失败。先旁路缓存，检查有效期、UA 和出口 IP，必要时缩短 TTL。 |
| `PlaybackInfo` 仍慢 | 检查插件版本、域名白名单、`ShortcutPath`、时长和内嵌主流。启动日志如有 `IMediaSourceManager service descriptor not found`，请检查插件加载和服务注册。 |

### 可选：定位 MKV 随机访问

在具备 FFprobe 的 Jellyfin 容器中选取一个有权访问的本地 STRM 文件，替换下方示例路径。命令读取第一个有效目标，输出经过筛选的 HTTP 状态、Range 和读取统计。只对受信任的文件执行，避免在共享终端或开启命令追踪时处理签名地址。原始 trace 可能包含凭据，不要上传完整日志。

```bash
(
set +x
file='/media/example.strm'
url=$(awk '{sub(/\r$/, ""); if ($0 !~ /^[[:space:]]*(#|$)/) {print; exit}}' "$file")
case "$url" in
    https://*) ;;
    *) echo "请检查 STRM 文件和 HTTPS 目标" >&2; exit 1 ;;
esac
set -o pipefail
time /usr/lib/jellyfin-ffmpeg/ffprobe -loglevel trace \
    -analyzeduration 200M -probesize 1G -i "$url" \
    -print_format json -show_streams -show_chapters -show_format \
    2>&1 >/dev/null |
    grep -Eo 'HTTP/[0-9.]+ [0-9]{3}|Range: bytes=[0-9-]+|Statistics: [0-9]+ bytes read, [0-9]+ seeks|(Before|After) avformat_find_stream_info\(\) pos: [0-9]+ bytes read:[0-9]+ seeks:[0-9]+'
)
```

探测参数取自 [Jellyfin 12.1 默认配置](https://github.com/jellyfin/jellyfin/blob/v12.1/Emby.Server.Implementations/ConfigurationOptions.cs#L18-L19)，具体部署可覆盖。手动运行 FFprobe 会主动探测媒体，不经过 StrmTool 的播放判定。即使 NPM 缓存生效，依然可能看到三次 302，是否回源以代理日志为准。

### 脱敏实测参考

同一浏览器对两个 MKV 剧集样本从头播放，视频复制、音频转 AAC、HLS 输出。起播耗时从点击播放计到 HTML 媒体元素触发 `playing`。表中为两个样本的平均值，单位为秒。

| 阶段 | 优化前 | 两项启用后首次播放 | 60 秒内复播 |
| --- | ---: | ---: | ---: |
| PlaybackInfo | 6.99 | 0.05 | 0.04 |
| HLS 初始化分片 | 6.19 | 2.63 | 1.58 |
| 点击到开始播放 | 15.68 | 5.32 | 3.93 |

完整起播时间还包含剧集列表、播放器初始化、播放列表及解码。两项同时启用后，首次和复播平均耗时分别降低约 66% 和 75%。样本量小，浏览器计时与代理命中日志分开采集，首次播放的缓存状态未逐次核对。实际收益取决于容器布局、网络延迟、网盘后端和播放模式。

## 6. 回退和维护

1. 先在 NPM 的 `/d/` 位置移除 `include /data/nginx/custom/strm302-location.conf;` 并保存。若专门为本方案新建了该位置，可恢复原有路由。确认原有访问控制有效。
2. 再在 NPM 容器执行以下命令，仅撤回本文加入的全局引用。保留其他自定义配置和备份。

```sh
sed -i '/# strm302-managed$/d' /data/nginx/custom/http_top.conf
nginx -t && nginx -s reload
```

3. 停用引用后，按本机敏感数据保留策略处理专用缓存目录和诊断日志。长期保留诊断日志时请配置轮转。若需单独回退插件，先备份配置，在 Jellyfin 中禁用本插件并重启，再复查起播和媒体信息。
