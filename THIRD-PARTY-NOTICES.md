# 第三方组件声明

ToonReader 使用了以下开源组件，各自的许可与版权归其作者所有。

## 随程序一起分发（运行时依赖）

| 组件 | 版本 | 许可 | 用途 |
|---|---|---|---|
| [Vortice.Windows](https://github.com/amerkoleci/Vortice.Windows)（Vortice.Direct3D11 / Direct2D1 / DXGI / Direct3D9） | 3.8.3 | MIT | D3D11 / D2D1 / D3D9Ex 直绘与共享纹理 |
| [SharpCompress](https://github.com/adamhathcock/sharpcompress) | 0.50.12 | MIT | zip / rar / 7z / tar 读取 |
| [Microsoft.Data.Sqlite](https://github.com/dotnet/efcore) | 8.0.34 | MIT | 阅读进度库 |
| [SQLitePCLRaw](https://github.com/ericsink/SQLitePCL.raw) + SQLite | 2.1.13 | Apache-2.0 / Public Domain | SQLite 原生绑定 |
| System.Memory、System.Text.Json 等 .NET 基础库 | 8.x | MIT | 运行时库 |
| .NET 8 运行时（自包含发布时随包分发） | 8.0.x | MIT | 运行环境 |
| [ONNX Runtime](https://github.com/microsoft/onnxruntime)（`Microsoft.ML.OnnxRuntime.DirectML` 与 `Microsoft.ML.OnnxRuntime.Managed`） | 1.24.4 | MIT（Microsoft） | 本地 ONNX 模型推理；DirectML 执行提供程序及 C# 绑定 |
| [DirectML](https://github.com/microsoft/DirectML)（`Microsoft.AI.DirectML` 原生运行库） | 1.15.4 | Microsoft DirectML 软件许可条款；随包另有 MIT 许可的示例/接口代码及第三方声明 | Windows GPU 推理设备 |
| [nunif / waifu2x](https://github.com/nagadomi/nunif) 的 `swin_unet_art_scale2x` 模型 | 内嵌，2× 保真档 | MIT，Copyright (C) 2019–2023 nagadomi | 阅读器内按需 AI 超分（本地推理） |

各项目的完整许可文本见对应仓库，或见 NuGet 包内 `LICENSE` 文件。

### AI 模型与推理运行时的随包文本

- 程序内嵌的是 nunif/waifu2x 的 `swin_unet_art_scale2x.onnx`，为固定输入尺寸做过填充修正的版本。文件 SHA-256 为 `490be4998c29052663e3859e6cfdb3d3f80f4a244f88e9c759e22c8d23faa30a`。模型许可见 [LICENSE-nunif-waifu2x.txt](src/ToonReader/Assets/UpscaleModels/LICENSE-nunif-waifu2x.txt)；发布包中位于 `app\Assets\UpscaleModels\`。
- ONNX Runtime 与 DirectML 原生库的许可、版权和第三方声明从对应 NuGet 包原样复制到 [Assets/Licenses](src/ToonReader/Assets/Licenses/)，随调试构建和发布包的 `app\Assets\Licenses\` 一起分发。文件名前缀标明所属组件；其中 Microsoft DirectML 的软件条款不等同于 MIT，也不适用于本项目自己的源码。
- 程序不下载模型、不调用云端推理服务；模型和推理运行时的第三方许可不改变本项目源码的 MIT 许可。

## 仅用于开发（不随程序分发）

- .NET 8 SDK
- Pillow（`tools/make_icon.py` 生成图标）
- 图标由本项目自行绘制（`tools/make_icon.py`），无第三方素材。

## 关于漫画内容

本软件不包含任何漫画内容。使用者需自备合法来源的文件，内容版权归原作者与出版社所有。
