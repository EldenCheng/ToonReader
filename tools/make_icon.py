# -*- coding: utf-8 -*-
"""
生成 ToonReader 应用图标（Design\icon-source.png + Design\app.ico）。

设计思路（条漫 = 竖向长条）：
  · 圆角方形底板：靛蓝 → 紫罗兰 竖向渐变，右下角压暗，左上角有微弱高光
  · 居中一张白色"长条纸"，带柔和投影，纸上是分格画面（三格 + 底部露出一格）
  · 底部那格是残缺的，暗示"往下还有"，正好是条漫的滚动语义

用法：python tools\make_icon.py
"""
import os
import sys

from PIL import Image, ImageDraw, ImageFilter

BASE = 1024          # 设计尺寸
SS = 4               # 超采样倍数（先画 4096，再缩回 1024）

HERE = os.path.dirname(os.path.abspath(__file__))
ROOT = os.path.dirname(HERE)
DESIGN = os.path.join(ROOT, "Design")


def lerp(a, b, t):
    return tuple(int(round(a[i] + (b[i] - a[i]) * t)) for i in range(3))


def vertical_gradient(size, top, bottom, radius, ss):
    """生成圆角矩形的竖向渐变。"""
    w, h = size
    grad = Image.new("RGB", (1, h), top)
    px = grad.load()
    for y in range(h):
        px[0, y] = lerp(top, bottom, y / max(1, h - 1))
    grad = grad.resize((w, h), Image.BILINEAR)
    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, w - 1, h - 1], radius=radius, fill=255)
    out = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)
    return out


def rounded_vertical_gradient(size, top, bottom, radius, box):
    w, h = size
    grad = Image.new("RGB", (1, h), top)
    px = grad.load()
    for y in range(h):
        px[0, y] = lerp(top, bottom, y / max(1, h - 1))
    grad = grad.resize((w, h), Image.BILINEAR)
    mask = Image.new("L", (w, h), 0)
    ImageDraw.Draw(mask).rounded_rectangle(box, radius=radius, fill=255)
    out = Image.new("RGBA", (w, h), (0, 0, 0, 0))
    out.paste(grad, (0, 0), mask)
    return out


def main():
    S = BASE * SS
    k = SS  # 坐标缩放系数

    # ---------- 底板 ----------
    bg = vertical_gradient((S, S), (108, 92, 246), (67, 56, 202), 224 * k, S)

    # 左上高光（径向渐变模拟）
    glow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    gd = ImageDraw.Draw(glow)
    gd.ellipse([-360 * k, -520 * k, 660 * k, 460 * k], fill=(255, 255, 255, 30))
    glow = glow.filter(ImageFilter.GaussianBlur(150 * k / 4))
    # 只保留底板范围内
    mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(mask).rounded_rectangle([0, 0, S - 1, S - 1], radius=224 * k, fill=255)
    bg = Image.alpha_composite(bg, Image.composite(glow, Image.new("RGBA", (S, S), (0, 0, 0, 0)), mask))

    # 右下压暗，增加体积感
    shade = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    sd = ImageDraw.Draw(shade)
    sd.ellipse([420 * k, 620 * k, 1240 * k, 1300 * k], fill=(12, 8, 60, 90))
    shade = shade.filter(ImageFilter.GaussianBlur(110 * k / 4))
    bg = Image.alpha_composite(bg, Image.composite(shade, Image.new("RGBA", (S, S), (0, 0, 0, 0)), mask))

    # ---------- 长条纸的投影 ----------
    page_box = (300 * k, 138 * k, 724 * k, 892 * k)
    shadow = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ImageDraw.Draw(shadow).rounded_rectangle(
        [page_box[0] + 4 * k, page_box[1] + 20 * k, page_box[2] + 4 * k, page_box[3] + 26 * k],
        radius=46 * k, fill=(24, 14, 70, 105))
    shadow = shadow.filter(ImageFilter.GaussianBlur(26 * k / 4))
    bg = Image.alpha_composite(bg, shadow)

    # ---------- 纸张本体 ----------
    paper = rounded_vertical_gradient((S, S), (255, 255, 255), (226, 233, 246), 44 * k, page_box)
    bg = Image.alpha_composite(bg, paper)

    # ---------- 分格画面 ----------
    d = ImageDraw.Draw(bg)
    left, right = 348 * k, 676 * k

    def panel(y0, y1, color, alpha=255):
        layer = Image.new("RGBA", (S, S), (0, 0, 0, 0))
        ImageDraw.Draw(layer).rounded_rectangle(
            [left, y0 * k, right, y1 * k], radius=20 * k, fill=color + (alpha,))
        return Image.alpha_composite(bg, layer)

    # 三格：靛蓝 / 琥珀 / 玫红；最后一格灰的自己滚出去、被纸边裁掉，暗示"往下还有"
    bg2 = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    d2 = ImageDraw.Draw(bg2)
    d2.rounded_rectangle([left, 186 * k, right, 348 * k], radius=20 * k, fill=(79, 70, 229, 255))
    d2.rounded_rectangle([left, 386 * k, right, 542 * k], radius=20 * k, fill=(245, 158, 11, 255))
    d2.rounded_rectangle([left, 580 * k, right, 726 * k], radius=20 * k, fill=(244, 63, 94, 255))
    d2.rounded_rectangle([left, 764 * k, right, 950 * k], radius=20 * k, fill=(203, 213, 225, 255))

    # 格子里加一点点"画面感"：圆 + 地平线，缩小后变成层次，不抢形状
    art = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ad = ImageDraw.Draw(art)
    ad.ellipse([392 * k, 214 * k, 452 * k, 274 * k], fill=(255, 255, 255, 210))
    ad.rounded_rectangle([392 * k, 300 * k, 632 * k, 316 * k], radius=8 * k, fill=(255, 255, 255, 120))
    ad.ellipse([452 * k, 404 * k, 536 * k, 488 * k], fill=(255, 255, 255, 190))
    ad.rounded_rectangle([392 * k, 504 * k, 632 * k, 520 * k], radius=8 * k, fill=(255, 255, 255, 110))
    ad.rounded_rectangle([392 * k, 600 * k, 500 * k, 700 * k], radius=10 * k, fill=(255, 255, 255, 170))
    ad.rounded_rectangle([518 * k, 632 * k, 632 * k, 700 * k], radius=10 * k, fill=(255, 255, 255, 110))

    # 所有分格统一按纸张形状裁剪：露出纸外的一律切掉
    content = Image.alpha_composite(bg2, art)
    paper_mask = Image.new("L", (S, S), 0)
    ImageDraw.Draw(paper_mask).rounded_rectangle(
        [page_box[0], page_box[1], page_box[2], page_box[3]], radius=44 * k, fill=255)
    bg = Image.alpha_composite(bg, Image.composite(content, Image.new("RGBA", (S, S), (0, 0, 0, 0)), paper_mask))

    # ---------- 纸张内圈高光，纸不再"贴"在底板上 ----------
    edge = Image.new("RGBA", (S, S), (0, 0, 0, 0))
    ImageDraw.Draw(edge).rounded_rectangle(
        [page_box[0], page_box[1], page_box[2], page_box[3]],
        radius=44 * k, outline=(255, 255, 255, 80), width=3 * k)
    bg = Image.alpha_composite(bg, edge)

    # ---------- 输出 ----------
    big = bg.resize((BASE, BASE), Image.LANCZOS)
    os.makedirs(DESIGN, exist_ok=True)
    png_path = os.path.join(DESIGN, "icon-source.png")
    big.save(png_path)

    ico_path = os.path.join(DESIGN, "app.ico")
    sizes = [16, 20, 24, 32, 40, 48, 64, 96, 128, 256]
    big.save(ico_path, format="ICO", sizes=[(s, s) for s in sizes])

    # 预览图：各尺寸在浅色/深色背景上的实际效果 + 32px 放大检查小尺寸可读性
    preview = Image.new("RGBA", (1280, 340), (245, 246, 250, 255))
    ImageDraw.Draw(preview).rectangle([0, 170, 1280, 340], fill=(32, 34, 44, 255))
    x = 24
    for s in [16, 24, 32, 48, 64, 128, 256]:
        t = big.resize((s, s), Image.LANCZOS)
        preview.alpha_composite(t, (x, 24))
        preview.alpha_composite(t, (x, 194))
        x += s + 22
    zoom = big.resize((32, 32), Image.LANCZOS).resize((160, 160), Image.NEAREST)
    preview.alpha_composite(zoom, (1090, 84))
    preview.save(os.path.join(DESIGN, "icon-preview.png"))

    print("生成完成：")
    print("  ", png_path)
    print("  ", ico_path, os.path.getsize(ico_path), "bytes")
    print("  ", os.path.join(DESIGN, "icon-preview.png"))


if __name__ == "__main__":
    sys.exit(main())
