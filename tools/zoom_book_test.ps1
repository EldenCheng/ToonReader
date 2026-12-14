# 缩放记忆往返测试（第1话改缩放 → 关闭 → 第2话应沿用同一比例）
# 用法: zoom_book_test.ps1 -Dir <同一部漫画的目录> -Ch1 <第1话文件> -Ch2 <第2话文件>
param(
    [Parameter(Mandatory = $true)][string]$Dir,
    [Parameter(Mandatory = $true)][string]$Ch1,
    [Parameter(Mandatory = $true)][string]$Ch2,
    [double]$Zoom = 0.83
)
$ErrorActionPreference = 'SilentlyContinue'
$bin = Join-Path $PSScriptRoot '..\src\ToonReader\bin\Debug\net8.0-windows'
$exe = '"' + (Resolve-Path (Join-Path $bin 'ToonReader.exe')).Path + '"'
$logDir = Join-Path $PSScriptRoot '..\runs'
New-Item -ItemType Directory -Force -Path $logDir | Out-Null

Get-Process -Name 'ToonReader*' | Stop-Process -Force
Start-Sleep -Milliseconds 600
# 第1话：强制缩放后正常关窗（应把值写到"整本书"键）
cmd /c "start `"`" $exe `"$Ch1`" --zoom=$Zoom --autoclose=9 --log=`"$logDir\zoom1.log`""
Start-Sleep -Seconds 13
# 第2话：不带 --zoom，看是否沿用
cmd /c "start `"`" $exe `"$Ch2`" --autoclose=9 --log=`"$logDir\zoom2.log`""
Start-Sleep -Seconds 13
Get-Process -Name 'ToonReader*' | Stop-Process -Force

"--- 第1话 ---"
Get-Content "$logDir\zoom1.log" -Encoding UTF8 | Select-String -Pattern '强制缩放|恢复本书缩放' | ForEach-Object { $_.Line }
"--- 第2话（应沿用同一比例）---"
Get-Content "$logDir\zoom2.log" -Encoding UTF8 | Select-String -Pattern '恢复本书缩放|迁移' | ForEach-Object { $_.Line }
"--- settings.json 中的整本书键 ---"
$j = Get-Content (Join-Path $bin 'settings.json') -Raw -Encoding UTF8 | ConvertFrom-Json
$key = (Resolve-Path $Dir).Path.TrimEnd('\')
$j.Zoom.PSObject.Properties | Where-Object { $_.Name -eq $key } | ForEach-Object { "$($_.Name) = $([math]::Round($_.Value,4))" }
