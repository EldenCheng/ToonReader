# 界面冒烟：启动 → 鼠标移到窗口底部唤出浮条 → 抓图 → F1 说明 → 抓图
# 用法: ui_smoke.ps1 [-Book <漫画文件>] [-Tag ui]
param(
    [string]$Book = "",
    [string]$Tag = "ui"
)
$ErrorActionPreference = 'SilentlyContinue'
Add-Type -AssemblyName System.Drawing
Add-Type -AssemblyName System.Windows.Forms
Add-Type @'
using System;
using System.Runtime.InteropServices;
public class Cur {
  [StructLayout(LayoutKind.Sequential)] public struct P { public int X, Y; }
  [DllImport("user32.dll")] public static extern bool SetCursorPos(int x, int y);
  [DllImport("user32.dll")] public static extern bool GetCursorPos(out P p);
  public static string Pos() { var p = new P(); GetCursorPos(out p); return $"({p.X},{p.Y})"; }
}
'@ -ErrorAction Stop

$repo = Split-Path -Parent $PSScriptRoot
$bin = Join-Path $repo 'src\ToonReader\bin\Debug\net8.0-windows'
$exe = Join-Path $bin 'ToonReader.exe'
$runDir = Join-Path $repo 'runs'
New-Item -ItemType Directory -Force -Path $runDir | Out-Null
if ([string]::IsNullOrWhiteSpace($Book)) { $Book = Join-Path $runDir 'fmt\test.cbz' }

Get-Process -Name 'ToonReader*' | Stop-Process -Force
Start-Sleep -Milliseconds 500
cmd /c "start `"`" `"$exe`" `"$Book`" --autoclose=60 --topmost --log=`"$(Join-Path $runDir "l$Tag.log")`""
Start-Sleep -Seconds 5
$wsh = New-Object -ComObject WScript.Shell
$proc = Get-Process ToonReader* | Select-Object -First 1
$wsh.AppActivate($proc.Id) | Out-Null
Start-Sleep -Milliseconds 800

$vs = [System.Windows.Forms.SystemInformation]::VirtualScreen
function Grab($path) {
    $bmp = New-Object System.Drawing.Bitmap $vs.Width, $vs.Height
    $g = [System.Drawing.Graphics]::FromImage($bmp)
    $g.CopyFromScreen($vs.Left, $vs.Top, 0, 0, $bmp.Size)
    $g.Dispose()
    $bmp.Save($path, [System.Drawing.Imaging.ImageFormat]::Png)
    $bmp.Dispose()
}

# 1) 鼠标放到窗口底部 → 浮条应浮出
"移动前光标 " + [Cur]::Pos()
[Cur]::SetCursorPos([int]($vs.Width * 0.5), [int]($vs.Height * 0.94)) | Out-Null
Start-Sleep -Milliseconds 200
"移动后光标 " + [Cur]::Pos()
Start-Sleep -Milliseconds 2500
Grab (Join-Path $runDir "$Tag-bottom.png")

# 2) F1 说明
$wsh.AppActivate($proc.Id) | Out-Null
Start-Sleep -Milliseconds 500
$wsh.SendKeys("{F1}")
Start-Sleep -Seconds 2
Grab (Join-Path $runDir "$Tag-help.png")
[Cur]::SetCursorPos(10, 10) | Out-Null
$wsh.SendKeys("{ESC}")
Start-Sleep -Milliseconds 500

"=== 日志 ==="
Get-Content (Join-Path $runDir "l$Tag.log") | Select-String -Pattern '源就绪|状态|模式识别|帮助' |
    Select-Object -First 4 | ForEach-Object { $_.Line }
