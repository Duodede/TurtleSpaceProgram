# -*- coding: utf-8 -*-
"""把游戏的音频资源（data/audio 下的 BGM / 音效 / 环境 / 语音文件）打成一个独立的 GitHub Release 资产，
并更新入库的 data/audio/manifest.json（音频资源走自己的 Release 线 audio-vN，和 models-vN / ui-vN 分开）。

用法（仓库根目录）：
    python tools/audio/pack_audio_release.py --tag audio-v1

产物：
    _scratch/audio_release/<tag>/tsp-audio-<vN>.zip   发布资产（上传到 GitHub Release 页）
    data/audio/manifest.json                           入库清单（release / url / sha256 / bytes / 文件清单）

zip 内路径与 manifest 的 files[].path 一一对应，相对于 data/audio/：
    bgm/space_orbital.wav
    bgm/reentry_calm.wav
    ...
    sfx/surf.wav
    sfx/splash.wav

本脚本不联网、不碰令牌（同 tools/ui/pack_ui_release.py）。打包后把 zip 上传到 GitHub Release：
    gh release create audio-v1 _scratch/audio_release/audio-v1/tsp-audio-v1.zip --title audio-v1 --notes "TSP audio assets"
或走 REST API（POST /repos/{owner}/{repo}/releases 建 Release，
POST https://uploads.github.com/repos/{owner}/{repo}/releases/{id}/assets?name=<archive> 上传资产）。
每次新包都用**新的** tag（audio-v2、audio-v3…），不要覆盖旧 Release 的资产。
拉取：scripts\\fetch-audio.cmd（TSP.Assets --manifest data\\audio\\manifest.json）。
"""
import argparse
import hashlib
import json
import zipfile
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
DEFAULT_REPO = "Duodede/TurtleSpaceProgram"
AUDIO_DIR = REPO / "data" / "audio"
FOLDERS = ("bgm", "sfx", "ambience", "voice")
EXTS = {".wav", ".ogg", ".mp3", ".flac"}
FIXED_ZIP_TIME = (2020, 1, 1, 0, 0, 0)  # 固定时间戳，让同一份产物每次打出的 zip 字节一致
TITLE = "TSP 音频资源包：BGM（太空/再入/再入激烈/VAB）、海浪环境音、落水音效"


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def collect_files():
    files = []
    for folder in FOLDERS:
        d = AUDIO_DIR / folder
        if not d.is_dir():
            continue
        for p in sorted(d.rglob("*")):
            if p.is_file() and p.suffix.lower() in EXTS:
                files.append(p)
    return files


def main():
    ap = argparse.ArgumentParser(description="打包 data/audio 音频资源为独立 Release 资产并更新 data/audio/manifest.json")
    ap.add_argument("--tag", required=True, help="Release tag，如 audio-v1（每次新包用新 tag，不要复用旧 tag）")
    ap.add_argument("--repo", default=DEFAULT_REPO, help="GitHub 仓库 owner/name")
    args = ap.parse_args()

    tag = args.tag
    if not tag.startswith("audio-"):
        raise SystemExit(f"[audio] tag 必须以 audio- 开头（例如 audio-v1），收到: {tag}")
    version = tag[len("audio-"):]  # audio-v1 -> v1

    files = collect_files()
    if not files:
        raise SystemExit(f"[audio] {AUDIO_DIR} 下没有可打包的音频文件（{', '.join(FOLDERS)}）")

    build = REPO / "_scratch" / "audio_release" / tag
    build.mkdir(parents=True, exist_ok=True)
    archive = f"tsp-audio-{version}.zip"
    archive_path = build / archive

    entries = []
    with zipfile.ZipFile(archive_path, "w", zipfile.ZIP_DEFLATED) as z:
        for p in files:
            rel = p.relative_to(AUDIO_DIR).as_posix()
            data = p.read_bytes()
            info = zipfile.ZipInfo(rel, date_time=FIXED_ZIP_TIME)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            z.writestr(info, data)
            entries.append({"path": rel, "sha256": hashlib.sha256(data).hexdigest(), "bytes": len(data)})

    entry = {
        "name": "audio",
        "title": TITLE,
        "archive": archive,
        "url": f"https://github.com/{args.repo}/releases/download/{tag}/{archive}",
        "sha256": sha256_file(archive_path),
        "bytes": archive_path.stat().st_size,
        "files": entries,
    }

    manifest_path = AUDIO_DIR / "manifest.json"
    manifest = {
        "schema": 1,
        "release": tag,
        "kind": "audio",
        "packages": [entry],
    }
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")

    print(f"[audio] {archive_path.relative_to(REPO).as_posix()}  sha256={entry['sha256']}  "
          f"{entry['bytes']} B  ({len(entries)} 个文件)")
    for e in entries:
        print(f"[audio]   {e['path']}  {e['bytes']} B")
    print(f"[audio] 已写入 {manifest_path.relative_to(REPO).as_posix()}")
    print(f"[audio] 下一步：把 zip 上传到 GitHub Release（tag {tag}，目标 main），"
          f"再跑 scripts\\fetch-audio.cmd 拉取校验 data/audio/")


if __name__ == "__main__":
    main()
