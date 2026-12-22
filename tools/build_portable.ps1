# 构建便携发布包
#   dist\ToonReader\ToonReader.exe   启动器（系统 csc.exe 编译，.NET Framework 4.8）
#   dist\ToonReader\app\             程序本体、.NET 8 运行时、模型与许可（都收在这里）
#   dist\ToonReader-<版本>-win-x64-portable.zip
# 用法: tools\build_portable.ps1 [-Version 1.2] [-Lite]
param(
    [string]$Version = '1.2',
    [switch]$Lite   # 精简版：不带 .NET 运行时（要求目标机装过 .NET 8 Desktop Runtime）
)
$ErrorActionPreference = 'Stop'
$repo = Split-Path -Parent $PSScriptRoot
Push-Location $repo
try {
    $env:DOTNET_SKIP_FIRST_TIME_EXPERIENCE = '1'
    $env:DOTNET_CLI_TELEMETRY_OPTOUT = '1'
    $env:DOTNET_NOLOGO = '1'
    if (-not $env:DOTNET_CLI_HOME) { $env:DOTNET_CLI_HOME = Join-Path $repo '.dotnethome' }
    if (-not $env:NUGET_PACKAGES) { $env:NUGET_PACKAGES = Join-Path $repo '.nuget' }

    Get-Process -Name 'ToonReader*' -ErrorAction SilentlyContinue | Stop-Process -Force
    Start-Sleep -Milliseconds 500

    $out = Join-Path $repo 'dist\ToonReader'
    $app = Join-Path $out 'app'
    if (Test-Path $out) { Remove-Item $out -Recurse -Force }
    New-Item -ItemType Directory -Force -Path $app | Out-Null

    # 1) 程序本体
    $selfContained = if ($Lite) { 'false' } else { 'true' }
    Write-Host "== publish (self-contained=$selfContained) =="
    & dotnet publish 'src\ToonReader\ToonReader.csproj' -c Release -r win-x64 `
        --self-contained $selfContained `
        -p:DebugType=None -p:DebugSymbols=false -p:SatelliteResourceLanguages=zh-Hans `
        -p:PublishReadyToRun=$(-not $Lite) `
        -o $app -v q --nologo
    if ($LASTEXITCODE -ne 0) { throw "dotnet publish 失败 ($LASTEXITCODE)" }
    # 根目录也放一份第三方声明，方便不进入 app\ 直接查看；详细运行时许可随 app\ 一起发布。
    Copy-Item -LiteralPath (Join-Path $repo 'THIRD-PARTY-NOTICES.md') -Destination (Join-Path $out 'THIRD-PARTY-NOTICES.md') -Force

    # 2) 启动器（系统自带 csc.exe，不需要 VS）
    $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
    if (-not (Test-Path $csc)) { throw "找不到 csc.exe：$csc" }
    Write-Host "== 编译启动器 =="
    & $csc /nologo /optimize+ /target:winexe "/out:$out\ToonReader.exe" `
        "/win32icon:$repo\Design\app.ico" `
        /r:System.Windows.Forms.dll `
        "$repo\tools\launcher\ToonReaderLauncher.cs"
    if ($LASTEXITCODE -ne 0) { throw "启动器编译失败 ($LASTEXITCODE)" }

    # 3) 打包（zip 里是单个 ToonReader\ 文件夹）
    $tag = if ($Lite) { 'lite' } else { 'portable' }
    $zip = Join-Path $repo "dist\ToonReader-$Version-win-x64-$tag.zip"
    if (Test-Path $zip) { Remove-Item $zip -Force }
    Write-Host "== 打包 =="
    Compress-Archive -Path $out -DestinationPath $zip -CompressionLevel Optimal

    $files = (Get-ChildItem $out -Recurse -File)
    "app 文件数: $($files.Count)"
    "目录大小: {0:N1} MB" -f (($files | Measure-Object Length -Sum).Sum / 1MB)
    "zip 大小: {0:N1} MB" -f ((Get-Item $zip).Length / 1MB)
    "输出: $zip"
}
finally { Pop-Location }
