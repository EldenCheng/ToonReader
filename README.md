# ToonReader 条漫阅读器

<img src="Design/icon-256.png" width="96" align="right" alt="ToonReader">

一个 Windows 原生的**本地**条漫（webtoon）阅读器：竖向无缝滚动、几万像素的长条直接拖、8K 大图不卡。
绿色便携，解压即用，不写注册表、不联网、不改动你的任何漫画文件。

- **竖向连续滚动**，条漫一格格往下滚，翻页/换话没有跳变
- **直接读压缩包**：`.cbz` `.zip` `.epub` `.rar` `.cbr` `.7z` `.cb7` `.tar` `.cbt`，或散图文件夹（不解压到临时目录）
- **整部连读**：`Ctrl+D` 选总目录，自动按话排序、首尾相接当成一本书
- **自动分格**：识别人物镜头之间的空隙，普通格一屏一格；极端细长格才在高度预算内适度放大并支持纵向滚动
- **本地书库**：把在追的漫画收进首页，支持封面卡片、搜索排序、章节网格、阅读进度、书签、自定义封面和删除记录
- **进度与缩放记忆**：按整本书记忆，关窗即存
- **三种模式**：条漫连续 / 单页 / 双页（左右开可切）
- GPU 直绘（D3D11 + D2D），后台多线程解码 + LRU 缓存，8K 长条也能满帧滚动

## 自动分格：一屏一格，也能读超长格

打开漫画后，点底部浮条的 **自动分格**（或按 `Ctrl+G`）。程序会逐章寻找画面之间的空白分隔，每分析完一章就能开始读，不必等整本结束；有可用分格时会自动进入分格模式，按 **Esc** 或点 **恢复原样** 可回到进入前的阅读方式。

- 普通格仍按原来的“一屏一格”居中显示，保留整格完整画面；同一气泡里的多行文字、断开的拟声词和被页边界切成两半的同一格会拼回一格。
- **只有极端细长、按原方式会缩成很窄一条的格**才会适度放大，比例同时受窗口宽度、源像素和 **2.75 屏内容高度**约束。超过一屏的部分用滚轮、方向键、空格、PgUp/PgDn 或按住画面上下拖动来读。
- 从格首出发，按 **空格或 PgDn 最多两下**就能看到这种长格的末尾；到边界后再按同方向才换格。约 3:1、原本就能整格看清的中度纵向格不会被放大。
- 分格结果按文件和检测版本缓存，并保留阅读位置；窗口改变后会重新判断显示方式，停在格首或格尾的位置仍会保持。

## 本地书库：把在追的漫画收在一起

不带文件启动时会先到**书库首页**。所有封面、章节、书签和进度都只保存在本机，不联网、不上传，也不会修改原始漫画文件。

- 用首页右上角的 **添加文件夹 / 添加压缩包** 入库；多章目录会按话排序，首页可按书名、作者等搜索，并按最近阅读、最近添加、书名或作者排序。
- 封面卡片显示阅读进度，点开详情可看章节网格、继续上次位置、选择任意一章或打开所在文件夹；刷新书库会增量同步新增或变化的章节。
- 阅读时按 `Ctrl+B` 可加当前页书签，详情页的书签标签可搜索、排序、跳转和编辑备注；也可以选 **把当前页设为书库封面…**。
- **从书库删除…** 只移除入库记录及其封面、书签、缓存等派生数据，**不会删除硬盘上的原图**。

## 下载与使用

到 [Releases](https://github.com/EldenCheng/ToonReader/releases) 下载 `ToonReader-<版本>-win-x64-portable.zip`，解压后得到：

```
ToonReader\
  ToonReader.exe      ← 双击这个
  app\                ← 程序本体和 .NET 运行时，别动、别单独拷走
  settings.json       ← 首次运行后生成（设置/缩放记忆）
  library.db          ← 首次运行后生成（书库、书签与阅读进度）
  covers\             ← 书库封面，按需生成
  bookmarks\          ← 书签缩略图，按需生成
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
powershell -ExecutionPolicy Bypass -File tools\build_portable.ps1 -Version 1.1
```

发布包里的 `ToonReader.exe` 是个极小的启动器（系统自带的 `csc.exe` 编译，.NET Framework 4.8），它把数据目录定在自己旁边、再转交参数启动 `app\ToonReader.exe`——这样 274 个运行时文件全收进 `app\`，根目录保持干净。

## 目录结构

```
src\ToonReader\      主程序（WPF + Vortice 直绘）
  ReaderCanvas.cs    渲染核心：滚动/缩放/条漫与页漫绘制/缓存
  PageSource.cs      cbz/zip/epub/rar/7z/tar/文件夹 的页面来源
  BookProvider.cs    整部漫画（多话拼接）的页面来源
  LibraryDb.cs       本地数据（SQLite 单文件：书库、进度、书签、分格缓存）
  LibraryView.cs / LibraryService.cs  书库首页、详情、章节与书签管理
  PanelAnalysis.cs / PanelCleanup.cs  自动分格分析、缓存与同对象复核
  LongPanelLayout.cs 极细长格的通用判定、受限放大与滚动范围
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
- 自动分格依赖画面间的空白分隔；没有明显分隔的连续画面会按整页一格处理，复杂混排不保证每页都符合预期
- 分格模式不提供自由缩放；只有符合条件的极端细长格可在格内上下滚动，普通格仍保持一屏一格

## 免责声明

本软件只是一个本地图片阅读器，**不提供、不下载、不分享任何漫画内容**。请自备合法来源的漫画文件，内容版权归原作者与出版社所有。

## 许可证

[MIT](LICENSE)。第三方组件（Vortice、SharpCompress、Microsoft.Data.Sqlite 等）的许可见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
