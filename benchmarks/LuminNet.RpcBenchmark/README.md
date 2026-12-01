# LuminNet 2.0 路由与 TCP RPC 实测

## 独立静态处理器

当前基准调用生成的 `session.RoundTripAsync(id)`。接收方使用独立的 `static void Handle(in RoundTrip request, ref int reply)`。两进程明文 TCP 回环，每轮预热 50,000 次，再连续计量 50,000 次。单在途三轮客户端和服务端的全窗口托管分配均为 0 B。32 在途三轮两端的窗口分配分别为 912/1,104 B、2,208/1,104 B、2,776/0 B。两种并发度三轮均无 Gen 0 回收。[独立 RPC 原始数据](standalone-allocation-windows-x64.json)

```sh
python benchmarks/LuminNet.RpcBenchmark/run.py --audit --count 50000 --lanes 1 32 --rounds 3
```

## 接口协议回显

客户端执行 `await session.Echo().RoundTripAsync(id)`，服务端直接返回整数。与本次修改前归档的特性协议程序在同一台 Windows x64 机器上交替运行，均为两个独立进程、明文 TCP 回环、单连接、.NET 10.0.9。每轮预热 2,048 次，测量 20,000 次，以下各列取三轮中位数。两个版本使用各自的公开 API 和编码路径。[各轮时间与进程分配](service-tcp-windows-x64.json)

| 在途 RPC | 版本 | RPC/s | P50 µs | P99 µs |
|---:|---|---:|---:|---:|
| 1 | 改前 | 10,649 | 84.5 | 211.1 |
| 1 | 接口服务 | 11,171 | 82.1 | 184.2 |
| 32 | 改前 | 44,670 | 685.3 | 1,326.2 |
| 32 | 接口服务 | 47,104 | 661.4 | 1,199.3 |

另做连续分配审计，每轮预热 50,000 次后测量 50,000 次，计数包括两个进程各自的运行时、工作线程和基准本身。32 在途审计使用一个生产者与预分配的任务数组，逐批发送与收取，和吞吐测试的 32 个独立循环具有不同调度行为。[逐轮完整窗口字节数](service-allocation-windows-x64.json)

| 在途 RPC | 第一轮 客户端/服务端 B | 第二轮 B | 第三轮 B |
|---:|---:|---:|---:|
| 1 | 0 / 0 | 0 / 32 | 0 / 0 |
| 32 | 1,984 / 1,104 | 480 / 0 | 280 / 0 |

所有审计窗口两端 Gen 0 回收均为零。32 在途另跑一次 500,000 次持续测量，客户端/服务端全窗口分别分配 17,712/22,280 B，两端 Gen 0 均为零。[持续测量原始数据](service-sustained-windows-x64.json)

定宽记录解码与同步分发另有同线程 10,000 次零分配回归断言。另一个回归测试每批建立 32 个真实 RPC 槽位，倒序投递回包后完成写入，预热后连续 32,000 次强类型回包解码、完成、回收记录到 0 B。该断言在同一线程运行以隔离套接字和调度器。异步业务、字符串、变长模型、Gate 和其他传输需要各自测量。

```sh
python benchmarks/LuminNet.RpcBenchmark/run.py --count 20000 --lanes 1 32 --rounds 3
python benchmarks/LuminNet.RpcBenchmark/run.py --audit --count 50000 --lanes 1 32 --rounds 3
```

## 历史特性协议的同机 TCP 回显

Windows x64 10.0.26200，i7-13650HX，20 个逻辑处理器。.NET SDK 11.0.100 构建 Release，目标运行时 .NET 10.0.9。使用 Workstation GC 并关闭分层编译。客户端和服务端分别运行在独立进程，通过一条 IPv4 回环 TCP 连接通信。每种并发预热 2,048 次，再执行 20,000 次，重复三轮。每个回复都校验业务 ID。LuminNet 使用默认的 RPC 等待策略，单请求超时为关闭状态，基准进程另有整轮超时。

LuminNet 使用生成的请求方法、LuminTask 1.0.7、LuminPack 2.0.0-rc.2 和回显整数 ID 的同步结构体处理器。

下表各列分别取三轮中位数。B/RPC 是全进程 `GC.GetTotalAllocatedBytes(true)` 的窗口差值除以成功往返次数，包含工作线程、框架、后台活动和测量程序。客户端窗口包含启动并发任务的固定开销，服务端窗口由两个控制请求划定。所有已记录轮次中两端 Gen 0 回收次数均为零。[逐轮吞吐、延迟与分配原始数据](results-windows-x64.json)

| 版本 | 在途 RPC | RPC/s | P50 µs | P99 µs | 客户端 B/RPC | 服务端 B/RPC |
|---|---:|---:|---:|---:|---:|---:|
| LuminNet 2.0 工作树 | 1 | 11,040 | 83.6 | 187.4 | 0.1132 | 0.0016 |
| LuminNet 2.0 工作树 | 32 | 43,792 | 749.9 | 1,237.1 | 3.8504 | 0 |

另一个单在途实验让同一个客户端异步循环跨过预热和计量边界。预热 50,000 次后，连续测 50,000 次。三轮完整窗口的客户端/服务端托管分配分别为 **224/2,192 B、0/0 B、0/0 B**。业务模型、线程池扩容、冷启动、异常路径和系统后台活动都会影响进程读数。此实验的计量范围限于上述 TCP 回显。[完整窗口原始数据](allocation-windows-x64.json)

本轮开始时另存了改前的运行库与生成器。单在途三轮中位数为 8,442 RPC/s，客户端 719.41 B/RPC，服务端 512.66 B/RPC。32 在途的两次成功运行分别为 24,434 和 25,500 RPC/s，第三轮在 200 秒超时，结果保留在数据中。该快照使用 LuminTask 1.0.2。运行库 SHA-256 为 `477992968052166B9DDA0E48CAE01594C4ABBF2F000C54C9C7556B194DAB75E3`，生成器为 `9DA3C4A420C2AFA23D166D94C5AF2D75B45AA63110878C1A4F18500C583561C9`。[改前原始数据](baseline-windows-x64.json)

## 路由数与栈帧

规模实验将 64 字节的不同结构体交给真实 LuminNet 源生成器，使用固定宽度的测试 codec 隔离路由成本。程序初始化生成的协议，逐条验证业务方法、未知操作码和错误 RPC ID，然后以固定随机序列分发一百万次。每种规模的计量循环都记录到 0 B 托管分配。下表的栈开销按 x64 入口序言中的栈预留和寄存器压栈之和计算，未计调用方返回地址、解码方法及业务方法自己的栈。

| 路由数 | 改前入口栈 | 本轮入口栈 | 改前入口机器码 | 本轮入口机器码 | 本轮 ns/次 |
|---:|---:|---:|---:|---:|---:|
| 8 | 424 B | 40 B | 3,211 B | 191 B | 10.2 |
| 128 | 14,920 B | 88 B | 23,739 B | 275 B | 20.3 |
| 1,024 | 148,008 B | 88 B | 133,209 B | 275 B | 27.1 |
| 4,096 | 未测 | 88 B | 未测 | 275 B | 58.9 |

8 条以内使用短 switch。较大协议在编译时生成桶边界、有序操作码与强类型处理器表。运行时根据桶范围迭代查找并核对完整操作码。即使操作码落在同一个桶，查找也使用二分。入口没有消息局部变量，每条路由的解码边界显式禁止内联。类型对应的委托在初始化时创建，codec 和初始化代码按 64 项分页。随着业务数量增加，静态表、各业务代码和指令缓存压力仍会增长。8 是当前的生成策略阈值。[改前 JIT 序言](dispatch-before-windows-x64.json) · [本轮 JIT 序言](dispatch-windows-x64.json)

## 收发路径与复测

EventPipe 分配栈在改前客户端记录到 `NetworkStream.ReadAsync(byte[], …)` 的 `ValueTaskSourceAsTask`、接收循环和 RPC 状态机。并发写入采样还捕获了 `SemaphoreSlim` 等待节点与 LuminPack 写流方法的异步状态机。当前接收器按连接预读，业务和 RPC 生命周期使用 LuminTask。等待回包及写完成时直接租用 LuminTask 源句柄。每个启用超时的会话复用一个计时器。明文 TCP 为相邻小帧合并发送，超过 16 KiB 的编码帧借用原缓冲区，完成后再释放所有权。TCP 写入线程共享一组按连接分配的 writer 池，每个池最多保留 16 个空闲 writer，超过 128 KiB 的底层缓冲区在归还时释放。

已有的 LuminNet 单进程基准另外测量了 Gate 往返。一次 10,000 次逐次 RPC 的 TCP 直连 P50/P99 为 88.3/194.9 µs，经 Gate 为 133.5/220.1 µs。这项测量在同一进程内运行。TCP、KCP 和 WebSocket 的直连、转发、并发和嵌套 RPC 由集成测试覆盖。

在仓库根目录运行，Windows 可以用 `py` 代替 `python`。

```shell
python benchmarks/LuminNet.RpcBenchmark/run.py --count 20000 --lanes 1 32 --rounds 3 --output artifacts/tcp-results.json
python benchmarks/LuminNet.RpcBenchmark/run.py --audit --count 50000 --lanes 1 --rounds 3 --output artifacts/allocation-results.json
python benchmarks/LuminNet.RpcBenchmark/dispatch_scale.py --counts 8 128 1024 4096 --output artifacts/dispatch-results.json
dotnet run -c Release --project benchmarks/LuminNet.Benchmark -- --rtt
dotnet test -c Release tests/LuminNet.Tests
```

`run.py --before PATH` 可加入事先保存的完整 Lumin 基准发布目录中的 `Lumin.dll`。`dispatch_scale.py --generator PATH` 可指定旧生成器 DLL。JIT 序言和机器码数字依赖运行时与指令集。

README 图表可以从原始结果复现。仓库根目录运行 python benchmarks/LuminNet.RpcBenchmark/chart.py。
