# -*- coding: utf-8 -*-
"""把 UI 资源（tools/ui 下的生成器产物）打包成 GitHub Release 资产并更新 data/ui/manifest.json。

用法（仓库根目录）：
    python tools/ui/pack_ui_release.py --tag ui-v1
    python tools/ui/pack_ui_release.py --tag ui-v2 --module staging

产物：
    _scratch/ui_release/<tag>/<archive>   发布资产（上传到 GitHub Release 页）
    data/ui/manifest.json                 入库清单（release / url / sha256 / bytes / 文件清单）
zip 内路径与 manifest 的 files[].path 一一对应：
    staging/icon_engine.png
    staging/icon_decoupler_stack.png
    staging/icon_decoupler_radial.png
    staging/staging_ui_preview.png

本脚本不联网、不碰令牌（见 AGENTS.md §3.14）。打包后自行上传 zip 到 GitHub Release：
    gh release create ui-v1 _scratch/ui_release/ui-v1/tsp-ui-staging-v1.zip --title ui-v1 --notes "..."
或走 REST API（POST /repos/{owner}/{repo}/releases 建 Release，
POST https://uploads.github.com/repos/{owner}/{repo}/releases/{id}/assets?name=<archive> 上传资产）。
每次新包都用**新的** tag（ui-v2、ui-v3…），不要覆盖旧 Release 的资产。
"""
import argparse
import hashlib
import importlib.util
import json
import shutil
import zipfile
from pathlib import Path

REPO = Path(__file__).resolve().parents[2]
DEFAULT_REPO = "Duodede/TurtleSpaceProgram"

# module -> (zip 内子目录, 说明)。新增 UI 模块时在这里登记 + 在 GENERATORS 里接上生成入口。
MODULES = {
    "staging": ("staging", "分级系统 UI：分级栏方形图标（发动机 / 堆叠分离器 / 径向分离器）+ 组装示意预览"),
}

FIXED_ZIP_TIME = (2020, 1, 1, 0, 0, 0)  # 固定时间戳，让同一份产物每次打出的 zip 字节一致


def load_generator(module):
    """每个 UI 模块对应 tools/ui/draw_<module>_ui.py，约定入口 generate(out_dir)。"""
    path = Path(__file__).with_name(f"draw_{module}_ui.py")
    if not path.exists():
        raise FileNotFoundError(f"缺少 UI 生成器: {path}")
    spec = importlib.util.spec_from_file_location(path.stem, path)
    mod = importlib.util.module_from_spec(spec)
    spec.loader.exec_module(mod)
    return mod


def sha256_file(path):
    h = hashlib.sha256()
    with open(path, "rb") as f:
        for chunk in iter(lambda: f.read(1 << 20), b""):
            h.update(chunk)
    return h.hexdigest()


def build_module(module, tag, repo):
    subdir, title = MODULES[module]
    version = tag[3:] if tag.startswith("ui-") else tag  # ui-v1 -> v1
    build = REPO / "_scratch" / "ui_release" / tag
    stage_dir = build / subdir
    if stage_dir.exists():
        shutil.rmtree(stage_dir)

    gen = load_generator(module)
    gen.generate(str(stage_dir))

    archive = f"tsp-ui-{module}-{version}.zip"
    archive_path = build / archive
    files = []
    with zipfile.ZipFile(archive_path, "w", zipfile.ZIP_DEFLATED) as z:
        for p in sorted(stage_dir.rglob("*")):
            if not p.is_file():
                continue
            rel = p.relative_to(build).as_posix()
            info = zipfile.ZipInfo(rel, date_time=FIXED_ZIP_TIME)
            info.compress_type = zipfile.ZIP_DEFLATED
            info.external_attr = 0o644 << 16
            z.writestr(info, p.read_bytes())
            files.append({"path": rel, "sha256": sha256_file(p), "bytes": p.stat().st_size})

    url = f"https://github.com/{repo}/releases/download/{tag}/{archive}"
    entry = {
        "name": module,
        "title": title,
        "archive": archive,
        "url": url,
        "sha256": sha256_file(archive_path),
        "bytes": archive_path.stat().st_size,
        "files": files,
    }
    return entry, archive_path


def main():
    ap = argparse.ArgumentParser(description="打包 UI 资源为 Release 资产并更新 data/ui/manifest.json")
    ap.add_argument("--tag", required=True, help="Release tag，如 ui-v1（每次新包用新 tag，不要复用旧 tag）")
    ap.add_argument("--module", action="append", choices=sorted(MODULES),
                    help="要打包的 UI 模块（可重复；默认 staging）")
    ap.add_argument("--repo", default=DEFAULT_REPO, help="GitHub 仓库 owner/name")
    args = ap.parse_args()
    modules = args.module or ["staging"]

    manifest_path = REPO / "data" / "ui" / "manifest.json"
    manifest = {"schema": 1, "release": args.tag, "kind": "ui", "packages": []}
    if manifest_path.exists():
        manifest = json.loads(manifest_path.read_text(encoding="utf-8"))
    manifest["schema"] = 1
    manifest["release"] = args.tag
    manifest["kind"] = "ui"

    kept = [p for p in manifest.get("packages", []) if p.get("name") not in modules]
    for m in modules:
        entry, archive_path = build_module(m, args.tag, args.repo)
        kept.append(entry)
        print(f"[ui] {m}: {archive_path.relative_to(REPO).as_posix()}  "
              f"sha256={entry['sha256']}  {entry['bytes']} B  ({len(entry['files'])} 个文件)")

    order = list(MODULES)
    kept.sort(key=lambda p: order.index(p["name"]) if p["name"] in order else 99)
    manifest["packages"] = kept
    manifest_path.parent.mkdir(parents=True, exist_ok=True)
    manifest_path.write_text(json.dumps(manifest, ensure_ascii=False, indent=2) + "\n", encoding="utf-8")
    print(f"[ui] 已写入 {manifest_path.relative_to(REPO).as_posix()}")
    print(f"[ui] 下一步：把 zip 上传到 GitHub Release（tag {args.tag}，目标 main），"
          f"再跑 scripts\\fetch-ui.cmd 拉取校验 data/ui/")


if __name__ == "__main__":
    main()
