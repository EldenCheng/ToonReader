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

各项目的完整许可文本见对应仓库，或见 NuGet 包内 `LICENSE` 文件。

## 仅用于开发（不随程序分发）

- .NET 8 SDK
- Pillow（`tools/make_icon.py` 生成图标）
- 图标由本项目自行绘制（`tools/make_icon.py`），无第三方素材。

## 关于漫画内容

本软件不包含任何漫画内容。使用者需自备合法来源的文件，内容版权归原作者与出版社所有。
