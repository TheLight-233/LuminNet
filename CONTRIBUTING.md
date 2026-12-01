# 贡献指南

从仓库根目录使用 .NET 11 SDK。以下命令覆盖生产库、生成器、CodeFix、示例、fuzz 和微基准项目的构建。

```bash
dotnet restore LuminNet.sln --locked-mode
dotnet build LuminNet.sln -c Release --no-restore -warnaserror
dotnet test LuminNet.sln -c Release --no-build --no-restore
```

修改依赖后用 `dotnet restore LuminNet.sln --force-evaluate` 更新并审查 `packages.lock.json`。修改收发语义时更新[线协议](docs/protocol.md)，用回环或内存流回归测试覆盖缓冲区所有权、帧边界及断连。修改诊断或 CodeFix 时，测试应运行真实 Roslyn 生成器，并在应用修改后重新运行诊断。性能变化附工作负载、运行时、硬件和原始数据。安全问题走[私有报告路径](SECURITY.md)。

提交前运行相关[工程检查](docs/validation.md)。候选包需通过[发布验证](docs/releasing.md)。
