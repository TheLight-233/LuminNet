# 项目结构

从仓库根目录打开 `LuminNet.sln`。解决方案使用与 LuminPack 相同职责的 `src`、`test`、`benchmark` 和 `tool` 分组，另设 `sample` 展示网络示例。

| 解决方案分组 | 仓库路径 | 项目职责 |
| --- | --- | --- |
| `src` | `src/LuminNet.Core` | v2 收发、会话、传输和公共 API。程序集和 NuGet 包名为 `LuminNet`。 |
| `src` | `src/LuminNet.Generator`、`src/LuminNet.CodeFixes` | 编译期协议生成及 Roslyn IDE 修复。两个生产程序集由生成器包交付。 |
| `test` | `tests/LuminNet.Tests` | 运行时单元测试及三传输回环。 |
| `test` | `tests/LuminNet.Tests.Generator`、`tests/LuminNet.Tests.CodeFixes` | 按生成器和 IDE 修复分离的 Roslyn 测试。 |
| `test` | `tests/LuminNet.Fuzzing`、`tests/LuminNet.Tests.PackageConsumer` | 帧解析 harness 与 NuGet 消费验证。解决方案用项目引用构建消费验证，发行脚本将其复制到隔离目录并切换为候选包引用。 |
| `benchmark` | `benchmarks/LuminNet.Benchmark` | BenchmarkDotNet 和直连/Gate RTT。 |
| `benchmark` | `benchmarks/LuminNet.RpcBenchmark` | 独立进程 TCP 基准、分发规模探针和 README 图表数据。 |
| `sample` | `samples/` | Client、Gate、Server 和共享协议程序集。 |
| `tool` | `tools/LuminNet.RepositoryChecks`、`eng/` | 解决方案结构检查、候选打包、覆盖率引导 fuzz 与共享版本属性。 |

运行时源码按核心收发、传输、声明与工具分区。生成器的诊断、数据模型和渲染代码各有目录。`src/Shared` 链入运行时与生成器以共享操作码算法，`tests/Shared` 集中测试框架属性与 Roslyn 测试准备。发布版本与关键依赖版本使用 [eng/Versions.props](../eng/Versions.props)，仓库级与源代码专用编译属性分别从根目录及 `src/Directory.Build.props` 导入。

工作流用结构检查确认各目录的项目都纳入解决方案且归在对应分组。

```powershell
pwsh -File tools/LuminNet.RepositoryChecks/check-solution.ps1
```
