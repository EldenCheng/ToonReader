# 阶段0构建辅助：因沙箱内 schannel TLS 不可用，用 Python(OpenSSL) 下载 NuGet 包到本地源。
# 用法: python fetch_nuget.py <本地源目录> <包名:版本> ...
import json, os, sys, urllib.request, xml.etree.ElementTree as ET

FLAT = "https://api.nuget.org/v3-flatcontainer/{0}/{1}/{0}.{1}.nupkg"
NUSPEC = "https://api.nuget.org/v3-flatcontainer/{0}/{1}/{0}.nuspec"
NS = {"n": "http://schemas.microsoft.com/packaging/2013/05/nuspec.xsd"}

def fetch(url, dst):
    if os.path.exists(dst) and os.path.getsize(dst) > 0:
        print("skip", os.path.basename(dst)); return
    print("get ", url)
    urllib.request.urlretrieve(url, dst)

def deps(pkg, ver):
    with urllib.request.urlopen(NUSPEC.format(pkg.lower(), ver.lower()), timeout=30) as r:
        tree = ET.fromstring(r.read())
    out = []
    for grp in tree.findall(".//n:dependencies/n:group", NS):
        tf = grp.get("targetFramework", "")
        if tf == "" or any(t in tf for t in ("net6.0", "net7.0", "net8.0", "netstandard")):
            for d in grp.findall("n:dependency", NS):
                if d.get("id") not in ("NETStandard.Library",):
                    out.append((d.get("id"), d.get("version")))
    return out

def main():
    outdir = sys.argv[1]
    os.makedirs(outdir, exist_ok=True)
    queue = [tuple(a.split(":", 1)) for a in sys.argv[2:]]
    seen = set(queue)
    while queue:
        pkg, ver = queue.pop(0)
        nupkg = os.path.join(outdir, f"{pkg.lower()}.{ver.lower()}.nupkg")
        fetch(FLAT.format(pkg.lower(), ver.lower()), nupkg)
        for dep, dver in deps(pkg, ver):
            if dver and (dep, dver) not in seen:
                seen.add((dep, dver))
                queue.append((dep, dver))
    print("done,", len(seen), "packages")

main()
