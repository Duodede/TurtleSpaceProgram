# -*- coding: utf-8 -*-
"""TSP 分级系统 UI：KSP 风格扁平图标 + 组装示意（纯程序绘制，Pillow）。

规则见 AGENTS.md §3.14（UI 资源与独立 Release 包 `ui-vN`）。发布流程：
    1) 直接改本脚本（图形/配色）或新增同类生成器；
    2) 运行 tools/ui/pack_ui_release.py --tag ui-vN 生成 zip 并更新 data/ui/manifest.json；
    3) 把 zip 上传到 GitHub Release（tag 与 manifest 一致）；
    4) scripts/fetch-ui.cmd 拉取校验到 data/ui/<module>/（gitignore）。

单独运行：python tools/ui/draw_staging_ui.py [--out DIR]
输出（默认写到脚本同目录）：
  icon_engine.png            发动机图标（方形框，512×512 透明圆角）
  icon_decoupler_stack.png   堆叠分离器图标（方形框，横向两板 + 橙色火花点）
  icon_decoupler_radial.png  径向分离器图标（方形框，竖向两板 + 橙色火花点）
  staging_ui_preview.png     总览图 1920×1080（三枚图标 + 分级栏组装示意）
"""
import argparse
import math
import os
from PIL import Image, ImageDraw, ImageFont

HERE = os.path.dirname(os.path.abspath(__file__))

# 调色板（扁平：无渐变、无阴影、无描边细节）
BG       = (17, 20, 26, 255)      # 面板底
PANEL    = (35, 40, 50, 255)      # 分级容器底
TILE     = (48, 55, 68, 255)      # 方形图标底
EDGE     = (88, 99, 118, 255)     # 方形外框
GLYPH    = (240, 243, 248, 255)   # 图标白
ACCENT   = (240, 128, 32, 255)    # KSP 橙（分级标签 / 火花点）
DIM      = (140, 151, 168, 255)
TEXT     = (174, 184, 200, 255)
WHITE    = (255, 255, 255, 255)
DIVIDER  = (34, 39, 48, 255)

SS = 4  # 矢量超采样倍数

FONT_BOLD = r"C:\Windows\Fonts\msyhbd.ttc"
FONT_REG  = r"C:\Windows\Fonts\msyh.ttc"
_fonts = {}


def font(path, size):
    key = (path, int(size))
    if key not in _fonts:
        _fonts[key] = ImageFont.truetype(path, int(size))
    return _fonts[key]


# ---------------------------------------------------------------- 图标图形（512 坐标系）

def glyph_engine(d, S):
    """发动机：左下是带肋喷管（唯一喷管），中间很短的一段腔体肩，右上是又短又大的截锥发动机座 + 厚法兰座面。"""
    k = S / 512.0
    cx = cy = 256.0
    c = math.cos(math.radians(45))
    s = math.sin(math.radians(45))
    ax, ay = c, -s   # 轴向：指向右上
    px, py = c, s    # 垂直轴：指向右下

    SCL, OFF = 1.15, 63.5  # 整体放大一点，并沿轴向居中

    def P(u, v):
        uu = (u + OFF) * SCL
        vv = v * SCL
        return ((cx + uu * ax + vv * px) * k, (cy + uu * ay + vv * py) * k)

    # 1) 左下：带肋喷管（三段逐级外扩的带子，中间留缝）—— 全图形唯一的喷管
    def r_bell(u):
        return 27.0 + (74.0 - 27.0) * ((-u - 42.0) / 134.0)

    for u0, u1 in ((-48, -82), (-90, -124), (-132, -172)):
        r0, r1 = r_bell(u0), r_bell(u1)
        d.polygon([P(u0, -r0), P(u0, r0), P(u1, r1), P(u1, -r1)], fill=GLYPH)

    # 2) 中段：很短的燃烧室肩（不是球）
    d.polygon([P(-52, -31), P(-32, -35), P(-16, -28),
               P(-16, 28), P(-32, 35), P(-52, 31)], fill=GLYPH)

    def ell(cu, cv, ru, rv, n=28):
        return [P(cu + ru * math.cos(2 * math.pi * i / n),
                  cv + rv * math.sin(2 * math.pi * i / n)) for i in range(n)]

    # 3) 右上：发动机座 —— 又短又大的截锥 + 厚实的圆角法兰座面（上半截整体压短）
    d.polygon([P(-16, -28), P(26, -56), P(26, 56), P(-16, 28)], fill=GLYPH)
    # 座面侧视：一条厚圆角板（胶囊：矩形 + 两端圆头）
    d.polygon([P(24, -58), P(24, 58), P(44, 58), P(44, -58)], fill=GLYPH)
    d.polygon(ell(34, 58, 11, 11), fill=GLYPH)
    d.polygon(ell(34, -58, 11, 11), fill=GLYPH)


def glyph_decoupler(d, S, vertical=False):
    """分离器：两块分离板 + 中央火花点（横向两板 = 堆叠分离器，竖向两板 = 径向分离器）。"""
    k = S / 512.0
    half_len, half_thick, off = 126, 27, 86
    if not vertical:
        for sy in (-off, off):
            d.rounded_rectangle(
                [(256 - half_len) * k, (256 + sy - half_thick) * k,
                 (256 + half_len) * k, (256 + sy + half_thick) * k],
                radius=14 * k, fill=GLYPH)
    else:
        for sx in (-off, off):
            d.rounded_rectangle(
                [(256 + sx - half_thick) * k, (256 - half_len) * k,
                 (256 + sx + half_thick) * k, (256 + half_len) * k],
                radius=14 * k, fill=GLYPH)
    r = 25 * k
    d.ellipse([256 * k - r, 256 * k - r, 256 * k + r, 256 * k + r], fill=ACCENT)


GLYPHS = {
    "engine": glyph_engine,
    "decoupler_stack": lambda d, S: glyph_decoupler(d, S, vertical=False),
    "decoupler_radial": lambda d, S: glyph_decoupler(d, S, vertical=True),
}

ICON_FILES = {
    "engine": "icon_engine.png",
    "decoupler_stack": "icon_decoupler_stack.png",
    "decoupler_radial": "icon_decoupler_radial.png",
}


def make_tile(size, glyph):
    """画一个圆角方形图标框（透明圆角），返回 RGBA。"""
    S = size * SS
    img = Image.new("RGBA", (S, S), (TILE[0], TILE[1], TILE[2], 0))
    d = ImageDraw.Draw(img)
    r = S * 0.17
    d.rounded_rectangle([0, 0, S - 1, S - 1], radius=r, fill=EDGE)
    m = max(2, int(round(S * 0.038)))
    d.rounded_rectangle([m, m, S - 1 - m, S - 1 - m], radius=r * 0.80, fill=TILE)
    glyph(d, S)
    return img.resize((size, size), Image.LANCZOS)


# ---------------------------------------------------------------- 分级标签（橙色斜纹标牌）

def draw_stage_header(d, x, y, w, h, num, bg=BG):
    """x,y,w,h 为像素坐标。橙色标牌：左侧三条斜纹，右侧级数，右下角 45° 斜切。"""
    r = h * 0.17
    d.rounded_rectangle([x, y, x + w, y + h], radius=r, fill=ACCENT)
    c = h * 0.42
    d.polygon([(x + w + 1, y + h - c), (x + w - c, y + h + 1), (x + w + 1, y + h + 1)], fill=bg)

    sh, dx, sw, gap = h * 0.60, h * 0.32, h * 0.20, h * 0.15
    yc = y + h * 0.5
    sx = x + h * 0.26
    for _ in range(3):
        d.polygon([(sx, yc + sh / 2), (sx + sw, yc + sh / 2),
                   (sx + sw + dx, yc - sh / 2), (sx + dx, yc - sh / 2)], fill=WHITE)
        sx += sw + gap

    d.text((x + w - h * 0.46, yc - h * 0.02), num,
           font=font(FONT_BOLD, h * 0.66), fill=WHITE, anchor="rm")


# ---------------------------------------------------------------- 总览图

def build_preview():
    W, H, F = 1920, 1080, 2
    img = Image.new("RGBA", (W * F, H * F), BG)
    d = ImageDraw.Draw(img)

    # 标题
    d.rounded_rectangle([80 * F, 66 * F, 88 * F, 116 * F], radius=4 * F, fill=ACCENT)
    d.text((110 * F, 62 * F), "分级系统 UI · 扁平风格", font=font(FONT_BOLD, 48 * F), fill=GLYPH)
    d.text((112 * F, 128 * F), "TSP · Staging Stack Icon Kit",
           font=font(FONT_REG, 24 * F), fill=DIM)

    # 左：分级栏组装示意
    cx = 320
    tile, pad, hh, tgap, sgap = 110, 11, 50, 9, 24
    y = 186
    stages = [
        (3, ["engine"]),
        (2, ["decoupler_stack", "engine"]),
        (1, ["decoupler_stack", "engine"]),
    ]
    for num, items in stages:
        n = len(items)
        cont_w = tile + 2 * pad
        head_w = cont_w + 10
        cont_h = pad * 2 + n * tile + (n - 1) * tgap
        top = y + hh - 3
        d.rounded_rectangle([(cx - cont_w / 2) * F, top * F,
                             (cx + cont_w / 2) * F, (top + cont_h) * F],
                            radius=14 * F, fill=PANEL)
        draw_stage_header(d, (cx - head_w / 2) * F, y * F, head_w * F, hh * F, str(num))
        ty = top + pad
        for it in items:
            t = make_tile(tile * F, GLYPHS[it])
            img.paste(t, (round((cx - tile / 2) * F), round(ty * F)), t)
            ty += tile + tgap
        y = top + cont_h + sgap
    d.text((cx * F, 1044 * F), "分级栏组装示意 · 自上而下 3 → 2 → 1 级",
           font=font(FONT_REG, 22 * F), fill=DIM, anchor="mm")

    # 右：三枚图标 + 文字
    rows = [
        ("engine", "发动机", "ENGINE", "本级的发动机，按一次空格点火"),
        ("decoupler_stack", "堆叠分离器", "STACK DECOUPLER", "上下两级之间的连接环，点火后脱开、抛离下面级"),
        ("decoupler_radial", "径向分离器", "RADIAL DECOUPLER", "侧面助推器的连接件，向侧面分离"),
    ]
    ts, rx, ry0, rgap = 250, 600, 172, 44
    ry = ry0
    for i, (key, cn, en, desc) in enumerate(rows):
        t = make_tile(ts * F, GLYPHS[key])
        img.paste(t, (rx * F, ry * F), t)
        tx = (rx + ts + 48) * F
        d.text((tx, (ry + 62) * F), cn, font=font(FONT_BOLD, 48 * F), fill=GLYPH, anchor="lm")
        d.text((tx, (ry + 120) * F), en, font=font(FONT_REG, 24 * F), fill=DIM, anchor="lm")
        d.text((tx, (ry + 178) * F), desc, font=font(FONT_REG, 27 * F), fill=TEXT, anchor="lm")
        if i < len(rows) - 1:
            ly = (ry + ts + rgap / 2) * F
            d.line([rx * F, ly, 1820 * F, ly], fill=DIVIDER, width=2 * F)
        ry += ts + rgap

    return img.convert("RGB").resize((W, H), Image.LANCZOS)


def generate(out_dir):
    """把整套分级 UI 资源写进 out_dir（不存在则创建）。"""
    os.makedirs(out_dir, exist_ok=True)
    for key, fn in ICON_FILES.items():
        make_tile(512, GLYPHS[key]).save(os.path.join(out_dir, fn))
        print("saved", os.path.join(out_dir, fn))
    build_preview().save(os.path.join(out_dir, "staging_ui_preview.png"))
    print("saved", os.path.join(out_dir, "staging_ui_preview.png"))


def main():
    ap = argparse.ArgumentParser(description="生成 TSP 分级系统 UI 资源（扁平 KSP 风格）")
    ap.add_argument("--out", default=HERE, help="输出目录（默认脚本所在目录）")
    args = ap.parse_args()
    generate(args.out)


if __name__ == "__main__":
    main()
