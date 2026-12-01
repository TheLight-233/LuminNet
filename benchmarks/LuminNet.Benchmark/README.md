# LuminNet 基准

BenchmarkDotNet 在独立进程中测量三种固定负载（32 B、4 KiB、64 KiB），包括编码对象并回填 v2 帧头，以及把同一 payload 解码进已有数组。准备阶段校验回包字节并确认使用原数组。每次运行输出环境信息、耗时、托管分配和格式化报告。

```bash
dotnet run -c Release --project benchmarks/LuminNet.Benchmark -- --filter '*FrameBenchmarks*' --job Short --artifacts artifacts/benchmarks
```

利用 `--job Dry` 对六个场景做运行与输出检查。性能比较应使用同一台机器、相同 SDK 与运行时、GC 和并行负载设置，重复测量并保存 JSON。共享 CI 性能数据适合观察趋势，正式回归判断使用同机基线。

另有 TCP 单在途回显测量。直连和经 Gate 各预热 500 次，并采集 10,000 次 RTT。每条回复校验请求 ID，报告 P50/P99。

```bash
dotnet run -c Release --project benchmarks/LuminNet.Benchmark -- --rtt --json artifacts/benchmarks/tcp-rtt.json
```

要测量全进程分配、并行吞吐或大协议分发规模，请使用[双进程 TCP 与路由规模报告](../LuminNet.RpcBenchmark/README.md)。该报告注明测试机器、框架版本、环境和每轮原始数据。

## Gate 接收缓冲区

`GateRoutingBenchmarks.ReadRepeatedRoute` 每次从内存流读取 256 个完整的转发帧头和相同的六字节别名，按单帧计量。在 Windows x64、i7-13650HX、.NET 10.0.9、BenchmarkDotNet ShortRun 下，三个测量轮次的均值从 **30.45 ns/帧** 降至 **12.36 ns/帧**。两次运行均测得 **0 B/帧** 托管分配。该基准覆盖预读窗口、帧头解析与路由缓存命中，端到端耗时另用上面的 RTT 基准测量。

```bash
dotnet run -c Release --project benchmarks/LuminNet.Benchmark -- --filter '*GateRoutingBenchmarks*' --job Short
```
