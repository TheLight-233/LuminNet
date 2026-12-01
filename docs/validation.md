# CI 与验证矩阵

| 检查 | 触发方式 | 证据 |
| --- | --- | --- |
| [CI](../.github/workflows/ci.yml) | PR、main、手动 | Windows、Linux、macOS Release 构建，TRX 与 Cobertura；解决方案结构与 GitHub 工作流语法检查。 |
| [CodeQL](../.github/workflows/codeql.yml) | PR、main、定时、手动 | C# 静态分析结果，发布到 GitHub Code scanning。 |
| [Protocol fuzzing](../.github/workflows/fuzz.yml) | PR、main、定时、手动 | 固定种子检查；定时和手动运行覆盖率引导测试；失败输入及日志。 |
| [Benchmarks](../.github/workflows/benchmark.yml) | PR、main、定时、手动 | Dry 检查基准与报告结构；定时和手动运行 Short 及 TCP RTT。 |
| [NuGet release](../.github/workflows/release.yml) | PR、手动、版本标签 | 包与符号、Source Link、独立消费端构建、TCP/KCP 回环、组装摘要。 |

常规测试按职责分为三个项目。运行时测试覆盖三个传输的直连和转发、嵌套 RPC、时间限制、发送背压、分片与包处理容量。生成器测试覆盖诊断、8/9 条分发阈值、64 条 codec 分页。CodeFix 项目独立验证 IDE 修改及批量修复。候选包消费测试在 .NET 8、9、10 上运行，并对 .NET Standard 2.1 验证编译资产。

在本机生成与 CI 一致的测试结果。

```bash
dotnet restore LuminNet.sln --locked-mode
dotnet build LuminNet.sln -c Release --no-restore -warnaserror
dotnet test LuminNet.sln -c Release --no-build --no-restore --logger trx --collect "XPlat Code Coverage" --results-directory artifacts/tests
```

NuGet 依赖使用锁定文件与 nuget.org 审计源。依赖更新由 Dependabot 提议。性能改动用[基准方法](../benchmarks/LuminNet.Benchmark/README.md)进行同机比较。完整发行前再运行[独立包验证](releasing.md)。
