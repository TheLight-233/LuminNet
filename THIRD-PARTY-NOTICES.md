# 第三方组件

| 组件 | 交付方式 | 来源 |
| --- | --- | --- |
| LuminKcp.Core 1.0.0.0 | 随运行时各 TFM 交付的 .NET Standard 2.1 托管程序集 | [LuminKcp](https://github.com/TheLight-233/LuminKcp) · [MIT 许可](src/LuminNet.Core/libs/LuminKcp.LICENSE) |
| LuminPack 2.0.0-rc.2 | NuGet 依赖 | [LuminPack](https://github.com/TheLight-233/LuminPack) |
| LuminTask 1.0.7 | NuGet 依赖 | [LuminTask](https://github.com/TheLight-233/LuminTask) |

`LuminKcp.Core.dll` 继承自 LuminNet 的初始公开源码提交 `a9c978a`。上游源码提交与该二进制的可复现构建对应关系尚未记录。发包时以仓库中的[固定 SHA-256](src/LuminNet.Core/libs/LuminKcp.Core.sha256)校验原件和每个打包副本。更新二进制时需同时更新摘要、许可来源和对应的上游构建记录，并重新运行 KCP 回环及候选包验证。
