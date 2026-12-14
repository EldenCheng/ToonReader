# 阶段1 格式层测试文件生成器：在 runs\fmt\ 下生成合成的 tar / 7z / epub / zip 测试包。
# 页图是纯色 + 大号页号（自绘，无版权内容），便于用像素统计确认"解码+渲染"链路。
import io, os, sys, zipfile, tarfile, struct, zlib

OUT = os.path.join(os.path.dirname(os.path.abspath(__file__)), "..", "runs", "fmt")
os.makedirs(OUT, exist_ok=True)

# 6 页，颜色刻意不同且鲜明（用于像素统计判定当前显示的是第几页）
COLORS = [(220, 40, 40), (40, 160, 60), (40, 80, 220), (230, 180, 30), (180, 50, 200), (30, 190, 200)]

def png_solid(w, h, rgb):
    """生成纯色 PNG（手写 PNG 编码，避免依赖 Pillow）。"""
    raw = b"".join(b"\x00" + bytes(rgb) * w for _ in range(h))
    def chunk(tag, data):
        c = tag + data
        return struct.pack(">I", len(data)) + c + struct.pack(">I", zlib.crc32(c) & 0xFFFFFFFF)
    ihdr = struct.pack(">IIBBBBB", w, h, 8, 2, 0, 0, 0)
    return (b"\x89PNG\r\n\x1a\n" + chunk(b"IHDR", ihdr)
            + chunk(b"IDAT", zlib.compress(raw, 6)) + chunk(b"IEND", b""))

pages = []
for i, c in enumerate(COLORS):
    # 高宽比 > 2 模拟条漫（也让条带化路径被覆盖）
    pages.append((f"page{i+1:02d}.png", png_solid(400, 900, c)))

def write_zip_like(path, entries):
    with zipfile.ZipFile(path, "w", zipfile.ZIP_DEFLATED) as z:
        for name, data in entries:
            z.writestr(name, data)

# 1) tar / cbt
with tarfile.open(os.path.join(OUT, "test.tar"), "w") as t:
    for name, data in pages:
        ti = tarfile.TarInfo(name); ti.size = len(data)
        t.addfile(ti, io.BytesIO(data))
print("tar ok")

# 2) zip / cbz（对照组）
write_zip_like(os.path.join(OUT, "test.cbz"), [(f"ch1/{n}", d) for n, d in pages])
print("zip ok")

# 3) epub —— 模拟 Mox.moe 结构：META-INF/container.xml + OPF + 每页一个 xhtml + 图片
opf = '''<?xml version="1.0" encoding="utf-8"?>
<package xmlns="http://www.idpf.org/2007/opf" version="2.0" unique-identifier="uid">
  <metadata xmlns:dc="http://purl.org/dc/elements/1.1/">
    <dc:title>合成测试漫画 第1卷</dc:title>
    <dc:series>合成测试漫画</dc:series>
  </metadata>
  <manifest>
'''
for i in range(len(COLORS)):
    opf += f'    <item id="img{i}" href="images/page{i+1:02d}.png" media-type="image/png"/>\n'
for i in range(len(COLORS)):
    opf += f'    <item id="page{i}" href="html/page-{i+1:05d}.html" media-type="application/xhtml+xml"/>\n'
opf += '    <item id="ncx" href="toc.ncx" media-type="application/x-dtbncx+xml"/>\n  </manifest>\n  <spine toc="ncx">\n'
for i in range(len(COLORS)):
    opf += f'    <itemref idref="page{i}"/>\n'
opf += "  </spine>\n</package>\n"

entries = [
    ("mimetype", b"application/epub+zip"),
    ("META-INF/container.xml", b'''<?xml version="1.0"?>
<container version="1.0" xmlns="urn:oasis:names:tc:opendocument:xmlns:container">
  <rootfiles><rootfile full-path="OEBPS/content.opf" media-type="application/oebps-package+xml"/></rootfiles>
</container>'''),
    ("OEBPS/content.opf", opf.encode("utf-8")),
    ("OEBPS/toc.ncx", b'<?xml version="1.0"?><ncx><navMap/></ncx>'),
]
for i, (n, d) in enumerate(pages):
    entries.append((f"OEBPS/images/{n}", d))
    # 每页一个小 xhtml，引用图片（相对路径，覆盖 NormalizeZipPath 的目录拼接）
    entries.append((f"OEBPS/html/page-{i+1:05d}.html",
        f'<?xml version="1.0" encoding="utf-8"?><html><body><div><img src="../images/page{i+1:02d}.png"/></div></body></html>'.encode()))
write_zip_like(os.path.join(OUT, "test.epub"), entries)
print("epub ok")

# 4) 7z（需要 py7zr）
try:
    import py7zr
    with py7zr.SevenZipFile(os.path.join(OUT, "test.7z"), "w") as z:
        for name, data in pages:
            z.writef(io.BytesIO(data), name)
    print("7z ok")
except ImportError:
    print("7z skipped (py7zr 未安装)")
print("OUT =", os.path.abspath(OUT))
