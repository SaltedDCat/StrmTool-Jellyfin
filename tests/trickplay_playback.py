"""Exercise a fresh Jellyfin server, from repository installation to playback APIs."""
import argparse
import hashlib
import json
from pathlib import Path
import secrets
import subprocess
import tempfile
import time
from urllib.error import HTTPError, URLError
from urllib.parse import quote
from urllib.request import Request, urlopen
from uuid import UUID, uuid4
import xml.etree.ElementTree as ET
from zipfile import ZipFile

ROOT = Path(__file__).resolve().parents[1]
PLUGIN = "StrmTool"
GUID = "6107fc8c-883a-4171-b70e-7590658706b9"


def install_source(files, archive):
    """Serve only the local build to the disposable test server."""
    entry = json.loads((ROOT / "manifest.json").read_text())[0]
    assert entry["guid"] == GUID and entry["name"] == PLUGIN
    project = ET.parse(ROOT / "StrmTool.csproj")
    version = project.findtext(".//AssemblyVersion")
    if len(version.split(".")) == 3:
        version += ".0"
    with tempfile.TemporaryDirectory() as temp:
        if not archive:
            archive = Path(temp) / "StrmTool.zip"
            with ZipFile(archive, "w") as package:
                package.write(ROOT / "bin/Release/net10.0/StrmTool.dll", "StrmTool.dll")
                package.write(ROOT / "thumb.png", "thumb.png")
        source = "http://127.0.0.1:9080"
        entry["versions"] = [{
            "version": version, "targetAbi": "12.1.0.0", "sourceUrl": source + "/StrmTool.zip",
            "checksum": hashlib.md5(archive.read_bytes(), usedforsecurity=False).hexdigest(),
            "timestamp": "2026-01-01T00:00:00Z", "changelog": "Integration test"
        }]
        manifest = Path(temp) / "manifest.json"
        manifest.write_text(json.dumps([entry]))
        docker("cp", str(archive), files + ":/srv/StrmTool.zip")
        docker("cp", str(manifest), files + ":/srv/manifest.json")
        return source + "/manifest.json"


def docker(*args):
    return subprocess.check_output(["docker", *args], text=True).strip()


def wait_for(check):
    for _ in range(120):
        try:
            result = check()
            if result:
                return result
        except (URLError, ConnectionError):
            pass
        time.sleep(1)
    raise RuntimeError(f"Timed out waiting for {check.__name__}")


def check_replacement(api, server, base_tile, expected_jpeg):
    def movies():
        items = json.loads(api("/Items?Recursive=true&IncludeItemTypes=Movie&Fields=Path,Trickplay"))["Items"]
        return {item["Path"]: item for item in items}

    names = ["Sidecar", "Internal", "Deleted"]
    for name in names:
        docker("exec", server, "cp", "/tmp/video.mp4", f"/media/{name}.mp4")
    api("/Library/Refresh", {})

    def originals_scanned():
        found = movies()
        return found if all(f"/media/{name}.mp4" in found for name in names) else None

    originals = wait_for(originals_scanned)
    internal_id = str(UUID(originals["/media/Internal.mp4"]["Id"]))
    roots = ["/media/Sidecar.trickplay", f"/config/data/trickplay/{internal_id[:2]}/{internal_id}",
             "/media/Deleted.trickplay"]
    for root in roots:
        layout = root + "/160 - 2x2"
        docker("exec", server, "mkdir", "-p", layout)
        docker("exec", server, "cp", base_tile, layout + "/0.jpg")

    replacements = ["/media/Sidecar.strm", "/media/Internal.STRM"]
    for replacement in replacements:
        docker("exec", server, "cp", "/media/Preview.strm", replacement)
    for name in names:
        docker("exec", server, "rm", f"/media/{name}.mp4")
    api("/Library/Refresh", {})

    def replacements_scanned():
        found = movies()
        if any(f"/media/{name}.mp4" in found for name in names):
            return None
        return found if all(found.get(path, {}).get("Trickplay") for path in replacements) else None

    found = wait_for(replacements_scanned)
    for path in replacements:
        item = found[path]
        item_id = UUID(item["Id"]).hex
        assert item_id != UUID(originals[path.rsplit(".", 1)[0] + ".mp4"]["Id"]).hex
        assert "160" in item["Trickplay"][item_id]
        url = f"/Videos/{item_id}/Trickplay/160/"
        playlist = api(url + "tiles.m3u8?MediaSourceId=" + item_id).decode()
        segment = next(line for line in playlist.splitlines() if line.startswith("0.jpg?"))
        assert api(url + segment) == expected_jpeg
    docker("exec", server, "test", "-f", roots[0] + "/160 - 2x2/0.jpg")
    docker("exec", server, "test", "!", "-d", roots[2])
    print("Verified same-name replacements for sidecar and internal storage, and ordinary deletion.")


def check_merged_versions(api, server):
    """Reproduce the missing streams with auto-extraction off and the local file as primary."""
    config_url = f"/Plugins/{GUID}/Configuration"
    config = json.loads(api(config_url))
    config["EnableAutoExtract"] = False
    api(config_url, config)
    primary = "/media/Primary.mp4"
    versions = ["/media/CloudA.strm", "/media/CloudB.strm"]
    docker("exec", server, "cp", "/tmp/video.mp4", primary)
    for path in versions:
        docker("exec", server, "cp", "/media/Preview.strm", path)
    api("/Library/Refresh", {})

    def movies():
        items = json.loads(api("/Items?Recursive=true&IncludeItemTypes=Movie&Fields=Path,MediaStreams"))["Items"]
        return {item["Path"]: item for item in items}

    def scanned():
        found = movies()
        if all(path in found for path in versions) and found.get(primary, {}).get("MediaStreams"):
            return found

    found = wait_for(scanned)
    assert all(not found[path].get("MediaStreams") for path in versions)
    ids = [found[path]["Id"] for path in [primary, *versions]]
    api("/Videos/MergeVersions?ids=" + ",".join(ids), {})
    visible = movies()
    assert primary in visible and all(path not in visible for path in versions)
    task = next(t for t in json.loads(api("/ScheduledTasks")) if t["Key"] == "StrmToolTask")
    api("/ScheduledTasks/Running/" + task["Id"], {})

    def extracted():
        for item_id in ids[1:]:
            item = json.loads(api("/Items/" + item_id))
            if not item.get("RunTimeTicks") or not any(s["Type"] == "Video" for s in item.get("MediaStreams", [])):
                return False
        return True

    wait_for(extracted)
    for path in versions:
        docker("exec", server, "test", "-s", "/media/strmmeta/" + Path(path).stem + ".strmtool-json")
    print("Verified media streams, runtime and separate caches for two merged STRM versions.")


def check_external_audio_rescan(api, server):
    """STRM copies must not invalidate audio discovery on unchanged local episodes."""
    def idle_scan():
        task = next(t for t in json.loads(api("/ScheduledTasks")) if t["Key"] == "RefreshLibrary")
        return task if task["State"] == "Idle" else None

    def scan():
        previous = wait_for(idle_scan).get("LastExecutionResult")
        api("/Library/Refresh", {})

        def finished():
            result = (idle_scan() or {}).get("LastExecutionResult")
            return result if result and result != previous else None

        result = wait_for(finished)
        assert result["Status"] == "Completed", result
        return result["StartTimeUtc"]

    wait_for(idle_scan)
    stem = "/shows/Demo/Season 1/S01E01 - Demo"
    docker("exec", server, "mkdir", "-p", str(Path(stem).parent))
    docker("exec", server, "cp", "/tmp/video.mp4", stem + ".mp4")
    docker("exec", server, "cp", "/media/Preview.strm", stem + ".strm115.strm")
    query = "/Items?Recursive=true&IncludeItemTypes=Episode&Fields=Path,MediaSources,MediaStreams"

    def episode():
        return next(i for i in json.loads(api(query))["Items"] if i.get("Path") == stem + ".mp4")

    def unchanged():
        since = scan()
        saved = json.loads(api(query + "&minDateLastSaved=" + quote(since)))["Items"]
        assert all(i["Id"] != primary["Id"] for i in saved), "Unchanged video was saved again"
        assert {s["Id"] for s in episode()["MediaSources"]} == source_ids

    scan()
    primary = episode()
    source_ids = {s["Id"] for s in primary["MediaSources"]}
    assert len(source_ids) == 2
    unchanged()
    docker("exec", server, "/usr/lib/jellyfin-ffmpeg/ffmpeg", "-loglevel", "error",
           "-f", "lavfi", "-i", "sine=frequency=440", "-t", "2", stem + ".ja.flac")
    scan()
    assert any(s["Type"] == "Audio" and s["IsExternal"] for s in episode()["MediaStreams"])
    unchanged()
    print("Verified stable STRM versions and discovery of a new external audio track on rescan.")


def run(server, files, repository):
    def address():
        return "http://" + docker("port", server, "8096/tcp").splitlines()[0]

    base = address()
    auth = 'MediaBrowser Client="PluginTest", Device="CI", DeviceId="strm-test", Version="1"'

    def api(path, data=None):
        headers = {"Authorization": auth, "Content-Type": "application/json"}
        body = json.dumps(data).encode() if data is not None else None
        with urlopen(Request(base + path, data=body, headers=headers), timeout=30) as response:
            return response.read()

    def ready():
        return api("/health") == b"Healthy"

    wait_for(ready)
    password = secrets.token_urlsafe(24)
    api("/Startup/User")
    api("/Startup/User", {"Name": "tester", "Password": password})
    api("/Startup/Complete", {})
    user = json.loads(api("/Users/AuthenticateByName", {"Username": "tester", "Pw": password}))
    auth += ', Token="' + user["AccessToken"] + '"'
    print("Installing from plugin repository", flush=True)
    api("/Repositories", [{"Name": PLUGIN, "Url": repository, "Enabled": True}])
    catalog = json.loads(api("/Packages/" + quote(PLUGIN)))
    api("/Packages/Installed/" + quote(PLUGIN) + "?assemblyGuid=" + catalog["guid"], {})
    api("/Repositories", [])
    docker("restart", server)
    docker("restart", files)
    base = address()
    wait_for(ready)
    plugins = json.loads(api("/Plugins"))
    assert any(p["Name"] == PLUGIN and p["Status"] == "Active" for p in plugins), plugins

    status = json.loads(api("/StrmTool/PatchStatus"))
    assert status["SubtitleStatus"] == status["AudioStatus"] == "Enabled", status
    assert status["HarmonyVersion"], status
    try:
        urlopen(base + "/StrmTool/PatchStatus", timeout=30).close()
    except HTTPError as error:
        assert error.code == 401, error
    else:
        raise AssertionError("Anonymous request could read patch status")

    config_url = f"/Plugins/{GUID}/Configuration"
    config = json.loads(api(config_url))
    assert config["RestrictStrmDomains"]
    config["AllowedStrmDomains"] = ["localhost"]
    api(config_url, config)

    # Create the TV library before the movie tests schedule scans and extraction.
    docker("exec", server, "mkdir", "-p", "/shows")
    api("/Library/VirtualFolders?name=Shows&paths=/shows&collectionType=tvshows&refreshLibrary=false",
        {"LibraryOptions": {"EnableRealtimeMonitor": False, "EnableInternetProviders": False}})

    print("Creating remote video, STRM and native Jellyfin tile sheets", flush=True)
    layout = "/media/Preview.trickplay/160 - 2x2"
    docker("exec", server, "mkdir", "-p", layout, "/media/Preview.trickplay/320 - 1x1")
    ffmpeg = ["exec", server, "/usr/lib/jellyfin-ffmpeg/ffmpeg", "-loglevel", "error",
              "-f", "lavfi", "-i"]
    docker(*ffmpeg, "color=blue:s=320x180", "-frames:v", "1", layout + "/0.jpg")
    docker(*ffmpeg, "color=red:s=320x180", "-frames:v", "1", layout + "/1.jpg")
    docker("exec", server, "cp", layout + "/0.jpg", "/media/Preview.trickplay/320 - 1x1/1.jpg")
    docker(*ffmpeg, "color=blue:s=160x90:r=1", "-t", "55", "-c:v", "libx264",
           "-movflags", "+faststart", "/tmp/video.mp4")
    with tempfile.TemporaryDirectory() as temp:
        path = Path(temp)
        docker("cp", server + ":/tmp/video.mp4", temp)
        docker("cp", str(path / "video.mp4"), files + ":/srv/video.mp4")
        (path / "Preview.strm").write_text("http://localhost:9080/video.mp4\n")
        docker("cp", str(path / "Preview.strm"), server + ":/media/Preview.strm")
        (path / "Preview.nfo").write_text("<movie><title>Preview</title><runtime>1</runtime></movie>")
        docker("cp", str(path / "Preview.nfo"), server + ":/media/Preview.nfo")
        docker("exec", server, "cp", "/media/Preview.strm", "/media/NoPreviews.strm")
        docker("exec", server, "mkdir", "-p", "/media/strmmeta")
        subtitle = path / "Preview.en.srt"
        subtitle.write_text("1\n00:00:01,000 --> 00:00:03,000\nStrmTool subtitle test\n\n")
        docker("cp", str(subtitle), server + ":/media/strmmeta/Preview.en.srt")
        api("/Library/VirtualFolders?name=Tests&paths=/media&collectionType=movies&refreshLibrary=true",
            {"LibraryOptions": {"EnableTrickplayImageExtraction": False, "SaveTrickplayWithMedia": False}})

        def preview_with_subtitles():
            # The item can appear in /Items before its external streams are saved.
            items = json.loads(api("/Items?Recursive=true&IncludeItemTypes=Movie&Fields=Path,Trickplay,MediaStreams"))["Items"]
            found = {i["Path"]: i for i in items}
            preview = found.get("/media/Preview.strm", {})
            if (len(items) == 2 and preview.get("Trickplay")
                    and any(s["Type"] == "Subtitle" and s["IsExternal"] for s in preview.get("MediaStreams", []))):
                return found

        movies = wait_for(preview_with_subtitles)
        assert not movies["/media/NoPreviews.strm"].get("Trickplay")
        item = movies["/media/Preview.strm"]
        source_id = item["Id"].replace("-", "")
        widths = item["Trickplay"][source_id]
        assert set(widths) == {"160"}, widths
        info = widths["160"]
        assert (info["Width"], info["Height"], info["TileWidth"], info["TileHeight"]) == (160, 90, 2, 2)
        url = f"/Videos/{source_id}/Trickplay/160/"
        playlist = api(url + "tiles.m3u8?MediaSourceId=" + source_id).decode()
        assert "#EXT-X-TILES:RESOLUTION=160x90,LAYOUT=2x2" in playlist
        segments = [line for line in playlist.splitlines() if line and not line.startswith("#")]
        assert len(segments) == 2 and 4 < info["ThumbnailCount"] <= 8
        for index, segment in enumerate(segments):
            assert segment.startswith(f"{index}.jpg?MediaSourceId={source_id}")
            docker("cp", f"{server}:{layout}/{index}.jpg", temp)
            assert api(url + segment) == (path / f"{index}.jpg").read_bytes()
        try:
            api(url + "2.jpg")
        except HTTPError as error:
            assert error.code == 404
        else:
            raise AssertionError("Out-of-range sheet returned success")

        playback = json.loads(api(f"/Items/{source_id}/PlaybackInfo", {}))
        assert any(s["Path"] == "http://localhost:9080/video.mp4" for s in playback["MediaSources"])
        source = next(s for s in playback["MediaSources"] if s["Path"] == "http://localhost:9080/video.mp4")
        subtitles = [s for s in source["MediaStreams"] if s["Type"] == "Subtitle" and s["IsExternal"]]
        assert len(subtitles) == 1, source
        stream = subtitles[0]["Index"]
        assert b"StrmTool subtitle test" in api(f"/Videos/{source_id}/{source['Id']}/Subtitles/{stream}/Stream.srt")
        print("Verified strmmeta subtitle discovery and subtitle delivery.", flush=True)
        check_replacement(api, server, layout + "/0.jpg", (path / "0.jpg").read_bytes())
        check_merged_versions(api, server)
        check_external_audio_rescan(api, server)
        print("Verified active plugin, remote playback source, manifest, HLS playlist and JPEG bytes.")


def main():
    parser = argparse.ArgumentParser()
    parser.add_argument("--archive", type=Path, help="Use a packaged StrmTool ZIP instead of the Release DLL")
    args = parser.parse_args()
    name = "strm-test-" + uuid4().hex[:10]
    files = name + "-files"
    server_image = "jellyfin/jellyfin:12.1"
    docker("run", "-d", "--name", name, "-p", "127.0.0.1::8096", server_image)
    try:
        docker("run", "-d", "--name", files, "--network", "container:" + name, "-w", "/srv",
               "python:3-alpine", "python", "-m", "http.server", "9080", "--bind", "127.0.0.1")
        try:
            run(name, files, install_source(files, args.archive))
        finally:
            docker("rm", "-fv", files)
    finally:
        docker("rm", "-fv", name)


if __name__ == "__main__":
    main()
