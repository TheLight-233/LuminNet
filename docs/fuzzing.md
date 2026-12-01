# 协议 fuzz

测试进程使用内存流驱动真实的 `FrameHeader`、`BufferedFrameReader` 和转发键解码。每个输入分别以连续和 7 字节分片方式读取。接受的头部、UTF-8 路由键和 payload 要能逐字节往返，读取分片应产生相同结果。测试限制输入为 16 KiB。预期的格式错误、截断或无效 UTF-8 可以被拒绝；意外异常、序列边界差异和非零子进程退出使检查失败。

## 确定性检查与回放

```bash
dotnet run -c Release --project tests/LuminNet.Fuzzing -- --smoke artifacts/fuzz-smoke 10000 233
dotnet run -c Release --project tests/LuminNet.Fuzzing -- --seed artifacts/fuzz-seeds
dotnet run -c Release --project tests/LuminNet.Fuzzing -- --replay artifacts/fuzz-seeds/Coalesced.bin
```

正向语料覆盖全部八种帧、重复缓存键、路由键变化及多帧粘连。每次固定种子测试会穷举语料的所有截断前缀，再执行指定次数的截断、拼接、位变异及随机输入。断言失败会保留触发输入与位置。可以用同一个 `--replay` 参数检查失败产物。

## 覆盖率引导

定时与手动 GitHub 工作流校验并使用固定的 Metalnem libFuzzer 桥接程序。脚本发布一份隔离的 harness，通过 SharpFuzz 插桩后，在指定时间和内存边界内运行。可在本机向脚本提供相应系统的 [libfuzzer-dotnet](https://github.com/Metalnem/libfuzzer-dotnet/releases/tag/v2025.05.02.0904) 可执行文件。

```powershell
pwsh -File eng/fuzz.ps1 -Output artifacts/fuzz-coverage -Driver /path/to/libfuzzer-dotnet -Seconds 120
```

成功日志位于 `libfuzzer.log`，失败样本位于 `failures/`。用未插桩的 harness 进行本地回放和回归验证。
