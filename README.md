# ToonReader 条漫阅读器

<img src="Design/icon-256.png" width="96" align="right" alt="ToonReader">

一个 Windows 原生的**本地**条漫（webtoon）阅读器：竖向无缝滚动、几万像素的长条直接拖、8K 大图不卡。
绿色便携，解压即用，不写注册表、不联网、不改动你的任何漫画文件。

- **竖向连续滚动**，条漫一格格往下滚，翻页/换话没有跳变
- **直接读压缩包**：`.cbz` `.zip` `.epub` `.rar` `.cbr` `.7z` `.cb7` `.tar` `.cbt`，或散图文件夹（不解压到临时目录）
- **整部连读**：`Ctrl+D` 选总目录，自动按话排序、首尾相接当成一本书
- **进度与缩放记忆**：按整本书记忆，关窗即存
- **三种模式**：条漫连续 / 单页 / 双页（左右开可切）
- GPU 直绘（D3D11 + D2D），后台多线程解码 + LRU 缓存，8K 长条也能满帧滚动

## 下载与使用

到 [Releases](https://github.com/EldenCheng/ToonReader/releases) 下载 `ToonReader-<版本>-win-x64-portable.zip`，解压后得到：

```
ToonReader\
  ToonReader.exe      ← 双击这个
  app\                ← 程序本体和 .NET 运行时，别动、别单独拷走
  settings.json       ← 首次运行后生成（设置/缩放记忆）
  library.db          ← 首次运行后生成（阅读进度）
```

- 不需要安装、不需要管理员权限、不需要装 .NET 运行时
- 必须**整包解压**（`ToonReader.exe` 和 `app\` 缺一不可），不要只拿 exe
- 设置和进度写在 `ToonReader.exe` 旁边的 `settings.json` / `library.db`，所以目录要可写；换机器、换 U 盘整目录拷走即可
- 首次运行可能弹 SmartScreen（未签名）：更多信息 → 仍要运行

详细说明（界面、快捷键、便携版限制、常见问题）：软件里按 **F1**，或看 [使用说明](Design/使用说明.md)。

## 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows）。

```powershell
# 调试运行
dotnet build src\ToonReader\ToonReader.csproj
src\ToonReader\bin\Debug\net8.0-windows\ToonReader.exe

# 发布便携包（改成 ToonReader.exe + app\ 的布局并打 zip，输出到 dist\）
powershell -ExecutionPolicy Bypass -File tools\build_portable.ps1 -Version 1.0.0
```

发布包里的 `ToonReader.exe` 是个极小的启动器（系统自带的 `csc.exe` 编译，.NET Framework 4.8），它把数据目录定在自己旁边、再转交参数启动 `app\ToonReader.exe`——这样 274 个运行时文件全收进 `app\`，根目录保持干净。

## 目录结构

```
src\ToonReader\      主程序（WPF + Vortice 直绘）
  ReaderCanvas.cs    渲染核心：滚动/缩放/条漫与页漫绘制/缓存
  PageSource.cs      cbz/zip/epub/rar/7z/tar/文件夹 的页面来源
  BookProvider.cs    整部漫画（多话拼接）的页面来源
  LibraryDb.cs       进度库（SQLite，单文件）
  BookPrefs.cs       设置与按书记忆的缩放
  AppPaths.cs        数据目录解析（启动器可用环境变量改）
Design\              设计文档（系统设计 / 项目实现 / 版本变更 / 使用说明）
tools\               构建与验证脚本（图标生成、截图、格式测试）
  build_portable.ps1 一键出便携包（app\ + 启动器 + zip）
  launcher\         便携版启动器源码（~15KB，系统 csc.exe 编译）
```

`Design\` 里的三份文档记录了完整的设计决策、踩过的坑和实测数据，想接着开发可以直接顺着看。

## 已知限制

- 只支持 Windows 10/11 x64；显卡需要支持 D3D11
- 未做代码签名，SmartScreen 会提示
- rar5 兼容性一般，遇到打不开的压缩包请转成 zip
- 自动分格（按格跳转）还没做，见 `Design\版本变更.md` 的后续计划

## 免责声明

本软件只是一个本地图片阅读器，**不提供、不下载、不分享任何漫画内容**。请自备合法来源的漫画文件，内容版权归原作者与出版社所有。

## 许可证

[MIT](LICENSE)。第三方组件（Vortice、SharpCompress、Microsoft.Data.Sqlite 等）的许可见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
