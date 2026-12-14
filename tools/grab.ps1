# 屏幕抓图 + 像素统计（不经 D3DImage/DXGI，GDI 全屏捕获 = 用户眼睛所见）
# 用法: grab.ps1 -Out <png路径> [-SkipTop 200]
param(
    [Parameter(Mandatory = $true)][string]$Out,
    [int]$SkipTop = 200   # 跳过 HUD 背景区，只统计画面区域
)
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$vs = [System.Windows.Forms.SystemInformation]::VirtualScreen
$bmp = New-Object System.Drawing.Bitmap $vs.Width, $vs.Height
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.CopyFromScreen($vs.Left, $vs.Top, 0, 0, $bmp.Size)
$g.Dispose()
$bmp.Save($Out, [System.Drawing.Imaging.ImageFormat]::Png)

# 统计画面区（跳过顶部 HUD）
$w = $bmp.Width; $h = $bmp.Height
$nonBlack = 0L; $sumLuma = 0L; $n = 0L
$buckets = @{}
for ($y = $SkipTop; $y -lt $h; $y += 6) {
    for ($x = 0; $x -lt $w; $x += 6) {
        $c = $bmp.GetPixel($x, $y)
        $luma = [int](($c.R + $c.G + $c.B) / 3)
        $sumLuma += $luma; $n++
        if ($luma -gt 8) { $nonBlack++ }
        $k = "$([int]($c.R/16)*16),$([int]($c.G/16)*16),$([int]($c.B/16)*16)"
        $buckets[$k] = 1 + $buckets[$k]
    }
}
$bmp.Dispose()
$pct = [math]::Round(100.0 * $nonBlack / $n, 2)
$avg = [math]::Round($sumLuma / [double]$n, 1)
$top = $buckets.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 4 |
       ForEach-Object { "$($_.Name)=$([math]::Round(100.0*$_.Value/$n,1))%" }
"grab=$Out 采样=$n 非黑占比=${pct}% 平均亮度=$avg 颜色桶=$($buckets.Count) 主色: $($top -join ' | ')"
if ($pct -lt 2) {
    "判定=全黑【警告】本机 DXGI/PrintWindow/GDI 抓图均可能因 NVIDIA MPO 叠加层返回全黑假象，"
    "     抓图全黑不能作为'软件黑屏'的证据。客观验收请改用 --dump（后缓冲导出 + D3D9 侧读回），"
    "     并配合显示器不休眠（先发一次鼠标输入）后重抓。"
}
elseif ($buckets.Count -lt 4) { "判定=单色块（可能是纯色探针）" }
else { "判定=有画面内容" }
