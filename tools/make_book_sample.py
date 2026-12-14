# 生成多章测试书：runs\fmt\book\第N话.cbz（每章 2 页，页色不同，便于按主色反推当前章）
import os, zipfile, sys

src = os.path.dirname(os.path.abspath(__file__))
fmt = os.path.join(src, "..", "runs", "fmt")
with zipfile.ZipFile(os.path.join(fmt, "test.cbz")) as z:
    pages = sorted(n for n in z.namelist() if n.endswith(".png"))
    data = {n: z.read(n) for n in pages}

book = os.path.join(fmt, "book")
os.makedirs(book, exist_ok=True)
groups = [pages[0:2], pages[2:4], pages[4:6]]
for ci, g in enumerate(groups, 1):
    p = os.path.join(book, f"第{ci}话.cbz")
    with zipfile.ZipFile(p, "w", zipfile.ZIP_DEFLATED) as z:
        for n in g:
            z.writestr(os.path.basename(n), data[n])
print("ok", sorted(os.listdir(book)))
