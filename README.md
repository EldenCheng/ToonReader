# ToonReader 条漫阅读器

<img src="Design/icon-256.png" width="96" align="right" alt="ToonReader">

一个 Windows 原生的**本地**条漫（webtoon）阅读器：竖向无缝滚动、几万像素的长条直接拖、8K 大图不卡。
绿色便携，解压即用，不写注册表、不联网、不改动你的任何漫画文件。

**当前版本：[v1.2（2026-12-22）](https://github.com/EldenCheng/ToonReader/releases/tag/v1.2)**。这一版新增阅读器内的[按需 AI 超分](Design/发布说明-v1.2.md)：只处理你当前打开或手动指定的整本内容，本机 2× 推理、完成即换装、可取消、可回退原图；不自动扫描，不上传。

- **竖向连续滚动**，条漫一格格往下滚，翻页/换话没有跳变
- **直接读压缩包**：`.cbz` `.zip` `.epub` `.rar` `.cbr` `.7z` `.cb7` `.tar` `.cbt`，或散图文件夹（不解压到临时目录）
- **整部连读**：`Ctrl+D` 选总目录，自动按话排序、首尾相接当成一本书
- **自动分格**：识别人物镜头之间的空隙，普通格一屏一格；极端细长格才在高度预算内适度放大并支持纵向滚动
- **本地书库**：把在追的漫画收进首页，支持封面卡片、搜索排序、章节网格、阅读进度、书签、自定义封面和删除记录
- **按需 AI 超分（可选）**：在阅读器内手动开启，只处理当前打开的单卷或整本书；本机 2× 推理、逐页即时换装、可停止，增强缓存有界回收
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

## 按需 AI 超分：只处理你打开的当前内容

AI 超分默认关闭，也不会在后台扫描书库。打开内容后点底部的 **AI 超分**，或从顶部菜单 **AI 超分 → 开启当前 AI 超分** 手动开始；再点一次可停止并恢复原图。菜单里的 **显示 AI 超分进度与说明** 可随时打开进度卡。推理全部在本机完成，不上传图片、不下载模型，也不修改原件或在原图旁生成结果。

- **当前范围**：单个压缩包或文件夹只处理当前这一份；以整本书打开的目录按真实章节顺序逐章、逐页处理，不会把整个书库排队。
- **提交即换装**：进度卡显示已用时间、已就绪页数、章/页位置、当前页的完成块数、新处理与复用缓存页数、最近速度与剩余估计。一页写稳缓存就立即通知阅读器换装；未处理、缺失或回收的页始终回退到原图，任务运行中仍可继续阅读。
- **只跳已处理前缀**：右侧进度条的可跳范围只延伸至从第一页起连续就绪的前缀；后面的页即使已算出，也要等前面补齐后才能拖过去。
- **本机 2× 保真**：随程序内嵌 waifu2x `swin_unet_art` 模型，384×384 外块加 72 像素上下文分块，结果 2 倍尺寸，灰度保持单通道、彩色保留 RGB，以 JPEG q94 缓存。不是 OCR、无损放大或“重制”，极细笔画、淡线和小字不保证被可靠还原。
- **自动回退**：优先 DirectML；初始化或推理异常会自动切到 CPU，并在进度卡提示。CPU 明显更慢，后续估计会按新速度重算。若 CPU 也失败，已提交页仍保留，当前页显示原图，可重试。
- **可停止、切换、关窗**：停止或切书后立即恢复原图显示；取消在分块间生效，已经完成的页仍留在缓存。关窗会先停止任务并等推理会话释放，不会留下继续写盘的后台任务。
- **有界衍生缓存**：默认位于程序数据目录的 `upscale-cache\`，按整份来源做 LRU，默认上限 **2 GiB**。缓存只保存增强 JPEG 和清单，不保存原件副本；在设置（F2）可查看占用并按需清除。开启过的同一来源重新打开会自动恢复；显式停止或清除后不再自动开启。

## 下载与使用

到 [Releases](https://github.com/EldenCheng/ToonReader/releases) 下载最新 `ToonReader-1.2-win-x64-portable.zip`（完整功能），解压后得到：

```
ToonReader\
  ToonReader.exe      ← 双击这个
  app\                ← 程序本体和 .NET 运行时，别动、别单独拷走
  settings.json       ← 首次运行后生成（设置/缩放记忆）
  library.db          ← 首次运行后生成（书库、书签与阅读进度）
  covers\             ← 书库封面，按需生成
  bookmarks\          ← 书签缩略图，按需生成
  upscale-cache\      ← 手动开启 AI 超分后按需生成（增强 JPEG；可清，默认上限 2 GiB）
```

- 不需要安装、不需要管理员权限、不需要装 .NET 运行时
- 必须**整包解压**（`ToonReader.exe` 和 `app\` 缺一不可），不要只拿 exe
- 构建与运行需 Windows 10/11 x64；DirectML 不可用时 AI 任务自动改用 CPU。未开启 AI 时不加载模型、不占用增强缓存
- 设置和进度写在 `ToonReader.exe` 旁边的 `settings.json` / `library.db`，所以目录要可写；换机器、换 U 盘整目录拷走即可
- 首次运行可能弹 SmartScreen（未签名）：更多信息 → 仍要运行

详细说明（界面、快捷键、便携版限制、常见问题）：软件里按 **F1**，或看 [使用说明](Design/使用说明.md)。这一版的新功能、升级方法和已知限制见 [v1.2 发布说明](Design/发布说明-v1.2.md)。

## 从源码构建

需要 [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0)（Windows）。

```powershell
# 调试运行
dotnet build src\ToonReader\ToonReader.csproj
src\ToonReader\bin\Debug\net8.0-windows\ToonReader.exe

# 发布便携包（改成 ToonReader.exe + app\ 的布局并打 zip，输出到 dist\）
powershell -ExecutionPolicy Bypass -File tools\build_portable.ps1 -Version 1.2

# 自动检查（需要 DirectML 的完整项）与真实样本定向入口
dotnet build tests\ToonReader.Checks\ToonReader.Checks.csproj -c Debug
tests\ToonReader.Checks\bin\Debug\net8.0-windows\ToonReader.Checks.exe --require-dml --ui
```

发布包里的 `ToonReader.exe` 是个极小的启动器（系统自带的 `csc.exe` 编译，.NET Framework 4.8），它把数据目录定在自己旁边、再转交参数启动 `app\ToonReader.exe`——这样运行时文件全收进 `app\`，根目录保持干净。

构建需还原 `Microsoft.ML.OnnxRuntime.DirectML`（含 x64 原生 DirectML/ONNX Runtime）与 `Vortice.*` 等 NuGet 包；模型、ONNX 推理库和 CPU 回退能力已包含在本地构建里，运行时不依赖 Python 或显卡驱动之外的下载。发布输出含两份第三方声明及各自许可文本；即使用 CPU 回退，也不要求存在独立 GPU。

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
  UpscaleModel.cs    WIC 解码/编码、ONNX Runtime DirectML/CPU 推理与分块
  UpscaleJob.cs      按当前范围逐章逐页任务、进度/ETA、取消与完成回收
  UpscaleCache.cs    2 GiB LRU、整份来源指纹、原子缓存提交与开关标记
  MainWindow.Upscale.cs / DecodePipeline.cs / ReaderCanvas.cs  AI 开关、进度卡、即时换装与已处理前缀导航
  Assets\UpscaleModels\  内嵌 ONNX 模型及模型许可
  Assets\Licenses\       ONNX Runtime / DirectML 随包许可与第三方声明
  BookPrefs.cs       设置与按书记忆的缩放
  AppPaths.cs        数据目录解析（启动器可用环境变量改）
tests\ToonReader.Checks\  核心/离屏 UI 自动回归与可选真实只读样本定向检查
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
- AI 超分默认关闭，当前只提供一种 2× 保真模型与 JPEG q94 衍生缓存；增强效果与耗时随显卡、驱动、CPU 和页面大小变化，不承诺小字/淡线可读或逐页质量；仅处理当前打开内容的整个范围，不能只框选局部，也没有并行人脸/文字保护
- AI 缓存上限当前不提供界面调节；结束任务后会严格回收，可能回收刚处理书的较早条目并使对应页回退原图。源文件或路径变化、模型/缓存格式变化会使旧增强缓存失效；缓存指纹是只读元数据而非内容哈希，内部阅读数据（书库、分格、书签、阅读进度）仍独立保存

## 免责声明

本软件只是一个本地图片阅读器，**不提供、不下载、不分享任何漫画内容**。请自备合法来源的漫画文件，内容版权归原作者与出版社所有。

## 许可证

[MIT](LICENSE)。第三方组件（Vortice、SharpCompress、Microsoft.Data.Sqlite 等）的许可见 [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md)。
