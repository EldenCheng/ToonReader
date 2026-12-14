# 格式层验收：逐个格式启动 → 抓图 → 统计主色（主色能反推当前显示的是第几页）
# 用法: fmt_test.ps1 -Files <文件...> [-WaitSec 6] [-Tag fmt]
param(
    [string[]]$Files,
    [int]$WaitSec = 6,
    [string]$Tag = "fmt"
)
$ErrorActionPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms

$repo = Split-Path -Parent $PSScriptRoot
$exe = Join-Path $repo 'src\ToonReader\bin\Debug\net8.0-windows\ToonReader.exe'
$runDir = Join-Path $repo 'runs'
New-Item -ItemType Directory -Force -Path $runDir | Out-Null
$vs = [System.Windows.Forms.SystemInformation]::VirtualScreen

foreach ($f in $Files) {
    Get-Process -Name 'ToonReader*' | Stop-Process -Force
    Start-Sleep -Milliseconds 400
    $base = [IO.Path]::GetFileNameWithoutExtension($f)
    $log = Join-Path $runDir "l$Tag-$base.log"
    Remove-Item $log -ErrorAction SilentlyContinue
    cmd /c "start `"`" `"$exe`" `"$f`" --autoclose=$($WaitSec + 8) --log=`"$log`""
    Start-Sleep -Seconds $WaitSec

    $bmp = New-Object System.Drawing.Bitmap $vs.Width, $vs.Height
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($vs.Left, $vs.Top, 0, 0, $bmp.Size)
    $g.Dispose()
    $bmp.Save((Join-Path $runDir "g$Tag-$base.png"), [System.Drawing.Imaging.ImageFormat]::Png)

    $hist = @{}
    $nonBlack = 0; $n = 0
    for ($y = 250; $y -lt $bmp.Height; $y += 8) {
        for ($x = 0; $x -lt $bmp.Width; $x += 8) {
            $c = $bmp.GetPixel($x, $y); $n++
            if ((($c.R + $c.G + $c.B) / 3) -gt 8) { $nonBlack++ }
            $k = "$([int]($c.R/16)*16),$([int]($c.G/16)*16),$([int]($c.B/16)*16)"
            $hist[$k] = 1 + $hist[$k]
        }
    }
    $bmp.Dispose()
    $top = $hist.GetEnumerator() | Sort-Object Value -Descending | Select-Object -First 3
    $pct = [math]::Round(100.0 * $nonBlack / $n, 1)
    $colorStr = ($top | ForEach-Object { "$($_.Name)=$([math]::Round(100.0 * $_.Value / $n, 1))%" }) -join ' | '
    "[$([IO.Path]::GetFileName($f))] 非黑=$pct%  主色: $colorStr"
    Get-Content $log | Where-Object { $_ -match 'Provider|源就绪|打开失败|解码 page#0' } |
        Select-Object -First 3 | ForEach-Object { "    " + $_.Substring([Math]::Min(13, $_.Length)) }
    Get-Process -Name 'ToonReader*' | Stop-Process -Force
}
