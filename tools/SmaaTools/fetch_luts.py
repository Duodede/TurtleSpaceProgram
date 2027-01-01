"""Fetch the upstream SMAA 2.9 lookup tables and emit raw binary arrays for TSP.Render.

The area / search tables are the precomputed tables shipped with Jorge Jimenez's SMAA
reference implementation (MIT licence).  They are kept as raw bytes and embedded into
TSP.Render; the runtime uploads them as R8G8_UNORM (160x560) and R8_UNORM (64x16).

Usage:  python tools/SmaaTools/fetch_luts.py        (re-run from the repository root)
"""

from __future__ import annotations

import hashlib
import re
import subprocess
import sys
import urllib.request
from pathlib import Path

COMMIT = "71c806a838bdd7d517df19192a20f0c61b3ca29d"
BASE = f"https://raw.githubusercontent.com/iryoku/smaa/{COMMIT}"

ROOT = Path(__file__).resolve().parents[2]
TOOLS = Path(__file__).resolve().parent
OUT_DIR = ROOT / "src" / "TSP.Render" / "AntiAliasing"

# (file under tools/SmaaTools, URL path, expected sha256, output name, expected byte length)
FILES = [
    (
        "AreaTex.h",
        "Textures/AreaTex.h",
        "1933bf43ce86ba71f7ed5f0fa94b148610c634dc3395b9bc67a817d51ee73af2",
        "SmaaAreaTex.bin",
        160 * 560 * 2,
    ),
    (
        "SearchTex.h",
        "Textures/SearchTex.h",
        "1fac315ab5f87b60083c9b8387af17f056204d3d1bf21500f2acc5b3e8c1a37a",
        "SmaaSearchTex.bin",
        64 * 16,
    ),
]


def sha256(path: Path) -> str:
    return hashlib.sha256(path.read_bytes()).hexdigest()


def download(url: str, path: Path) -> None:
    """Fetch a file, trying urllib, curl and (on Windows) PowerShell; the SHA-256 check pins the content."""
    errors: list[str] = []
    try:
        urllib.request.urlretrieve(url, path)
        return
    except Exception as exc:  # e.g. a Python install without a working CA bundle
        errors.append(str(exc))
        path.unlink(missing_ok=True)

    candidates = [
        ["curl", "-fsSL", "--retry", "2", url, "-o", str(path)],
        ["powershell", "-NoProfile", "-Command", f"Invoke-WebRequest -Uri '{url}' -OutFile '{path}'"],
    ]
    for command in candidates:
        try:
            subprocess.run(command, check=True, capture_output=True)
            if path.exists():
                return
        except Exception as exc:
            errors.append(str(exc))
            path.unlink(missing_ok=True)

    raise SystemExit(f"could not download {url}: " + " | ".join(errors))


def fetch(name: str, url_path: str, expected: str) -> Path:
    path = TOOLS / name
    if not path.exists():
        print(f"downloading {url_path} @ {COMMIT[:12]}")
        download(f"{BASE}/{url_path}", path)
    actual = sha256(path)
    if actual != expected:
        raise SystemExit(f"{name}: sha256 mismatch (got {actual}, expected {expected})")
    return path


def parse_bytes(path: Path) -> bytes:
    text = path.read_text(encoding="utf-8", errors="replace")
    match = re.search(r"unsigned\s+char\s+\w+\s*\[\s*\]\s*=\s*\{(.*?)\}\s*;", text, re.S)
    if not match:
        raise SystemExit(f"{path.name}: byte array not found")
    values = re.findall(r"0x([0-9a-fA-F]{1,2})", match.group(1))
    return bytes(int(v, 16) for v in values)


def main() -> int:
    OUT_DIR.mkdir(parents=True, exist_ok=True)

    for name, url_path, expected, out_name, length in FILES:
        source = fetch(name, url_path, expected)
        data = parse_bytes(source)
        if len(data) != length:
            raise SystemExit(f"{out_name}: got {len(data)} bytes, expected {length}")
        out = OUT_DIR / out_name
        out.write_bytes(data)
        print(f"wrote {out.relative_to(ROOT)} ({len(data)} bytes, sha256 {sha256(out)[:16]}...)")

    license_path = TOOLS / "LICENSE.txt"
    if not license_path.exists():
        download(f"{BASE}/LICENSE.txt", license_path)
    (OUT_DIR / "SMAA-LICENSE.txt").write_bytes(license_path.read_bytes())

    (OUT_DIR / "README.md").write_text(
        "SMAA 1x lookup tables in this folder\n"
        "====================================\n\n"
        f"- Source: https://github.com/iryoku/smaa (commit {COMMIT})\n"
        "- AreaTex.h -> SmaaAreaTex.bin (160x560, RG8, 179200 bytes)\n"
        "- SearchTex.h -> SmaaSearchTex.bin (64x16, R8, 1024 bytes)\n"
        "- Licence: MIT, see SMAA-LICENSE.txt (copy of upstream LICENSE.txt)\n"
        "- Regenerate / verify: python tools/SmaaTools/fetch_luts.py\n\n"
        "The shaders in src/TSP.Render/ShaderSources.Smaa.cs are a GLSL 450 port of the SMAA 1x\n"
        "pipeline from the same upstream reference implementation (SMAA.hlsl, MIT).\n",
        encoding="utf-8",
    )
    print("done")
    return 0


if __name__ == "__main__":
    sys.exit(main())
