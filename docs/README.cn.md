<div align="center">

# ✨ LuminNet

**面向 .NET 的源生成网络与 RPC 框架**

*TCP · WebSocket · KCP · Gate 路由*

[![CI](https://github.com/TheLight-233/LuminNet/actions/workflows/ci.yml/badge.svg)](https://github.com/TheLight-233/LuminNet/actions/workflows/ci.yml)
[![Fuzzing](https://github.com/TheLight-233/LuminNet/actions/workflows/fuzz.yml/badge.svg)](https://github.com/TheLight-233/LuminNet/actions/workflows/fuzz.yml)
[![CodeQL](https://github.com/TheLight-233/LuminNet/actions/workflows/codeql.yml/badge.svg)](https://github.com/TheLight-233/LuminNet/actions/workflows/codeql.yml)
[![License](https://img.shields.io/github/license/TheLight-233/LuminNet?style=flat-square&label=License)](../LICENSE)
[![Stars](https://img.shields.io/github/stars/TheLight-233/LuminNet?style=flat-square&logo=github&label=Stars)](https://github.com/TheLight-233/LuminNet/stargazers)

![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![.NET Standard](https://img.shields.io/badge/.NET%20Standard-2.1-512BD4?style=flat-square&logo=dotnet&logoColor=white)

[English](../README.md) · **简体中文**

[快速开始](#-快速开始) ·
[.NET 特性](#-net-特性) ·
[文档](#-文档) ·
[基准测试](#-基准测试) ·
[发行包](#-发行包)

</div>

---

**LuminNet** 面向实时应用、游戏服务端和网关。在共享项目声明请求，服务端提供独立静态处理方法，客户端直接调用生成的扩展方法。Gate 按会话别名转发编码后的 payload，并关联不同连接上的 RPC 请求与回包。[线协议](protocol.md)

| 传输 | 典型用途 |
| --- | --- |
| TCP | 服务端与网关之间的流式连接 |
| WebSocket | 通过 WebSocket 基础设施传输二进制消息 |
| KCP | 基于 UDP 的可靠传输 |

## 🌟 .NET 特性

<table>
<tr>
<td width="50%" valign="top">

### ⚡ 源生成 RPC

Roslyn 生成强类型请求与响应方法、接收分发和 LuminPack 编解码调用。编译期诊断指出冲突的路由和不匹配的处理器声明。

</td>
<td width="50%" valign="top">

### ♻️ 复用接收对象

回包可填充已有对象，符合条件的处理器可复用请求与响应实例。协议指南说明对象所有权与复用边界。

</td>
</tr>
<tr>
<td valign="top">

### 🌐 三种传输

TCP、二进制 WebSocket 和 KCP 共用同一套帧格式，业务处理器使用同一套生成 API。

</td>
<td valign="top">

### 🔗 Gate 转发

纯转发 Gate 读取帧元数据，重映射 RPC ID，再透传 payload。应用可按会话与别名控制转发权限。

</td>
</tr>
<tr>
<td valign="top">

### 🛡️ 有界队列

每个会话可限制在途 RPC、等待处理的缓冲区和明文 TCP 写入队列。通过心跳和回包超时管理连接生命周期。

</td>
<td valign="top">

### 🧰 IDE 支持

生成器在声明处报告问题。兼容的 IDE 可批量修复 `partial`、`static` 和可见性。

</td>
</tr>
</table>

## 📦 安装

> [!IMPORTANT]
> 本文档对应 LuminNet 2.0。可本地打包或从发布工作流下载候选产物。v2 变更了线协议，请同步升级客户端、Gate 和服务端。

将候选包目录加入 NuGet 源。包含协议模型或处理器的项目引用运行库、生成器和 LuminPack。[从源码构建与获取候选包](getting-started.md)

```xml
<ItemGroup>
  <PackageReference Include="LuminNet" Version="2.0.0-rc.1" />
  <PackageReference Include="LuminNet.Generator" Version="2.0.0-rc.1" PrivateAssets="all" />
  <PackageReference Include="LuminPack" Version="2.0.0-rc.2" />
</ItemGroup>
```

运行库提供 `net8.0`、`net9.0`、`net10.0` 和 `netstandard2.1` 资产。本仓库使用 .NET 10 SDK 构建。

## 🚀 快速开始

使用 AI 编写业务代码时，可以把 `skills/luminnet` 目录复制到助手的技能目录。指南提供协议、静态处理器、客户端调用和 Gate 路由的写法。[LuminNet skill](../skills/luminnet/SKILL.md)

同一个 `Request` 可以单向发送，也可以作为 RPC 等待 `Response`。下面的完整 `Program.cs` 各发一次，输出 `322` 和 `2000`。

```csharp
using System;
using LuminNet;
using LuminNet.Enum;
using LuminNet.Generated;

try
{
    LuminNetwork.Listen(NetworkProtocol.Tcp, "127.0.0.1", 9000, RpcHandlers.All);
    using var session = await LuminNetwork.ConnectAsync(NetworkProtocol.Tcp, "127.0.0.1", 9000);
    await session.SendRequest(322);
    var request = new Request { ID = 1000 };
    Response response = await session.SendRpc(request);
    Console.WriteLine(response.ID); // 2000
}
finally { LuminNetwork.Shutdown(); }

public class Request : IMessage, IRpc<Response> { public int ID; }
public class Response { public int ID; }

public static class RequestHandler
{
    public static void LogRequest(Request message) => Console.WriteLine(message.ID);
    public static void Query(Request request, Response response) => response.ID = request.ID + 1000;
}
```

## 🧭 功能速览

<details>
<summary><strong>发送单向消息</strong></summary>

协议实现 `IMessage`，接收端在以 `Handler` 或 `Handlers` 结尾的静态类中写 `public static void LogRequest(Request message)`，方法名由业务决定。客户端可按字段调用 `await session.SendRequest(322)`，已有实例可调用 `await session.Send(request)`。发送完成表示本地帧已写出。

</details>

<details>
<summary><strong>通过 Gate 转发</strong></summary>

协议上加 `[LuminNetAutoSwitching("Server")]`，单向消息和 RPC 默认经 Gate 发到 `Server`。单次调用可用 `route: "World"` 改目标，或用 `route: null` 让当前对端处理。Gate 为后端连接注册别名并配置转发权限。[Gate 示例](../samples/LuminNet.Gate/Program.cs) · [安全策略](../SECURITY.md)

</details>

<details>
<summary><strong>复用已有回包对象</strong></summary>

使用特性协议时，调用 `SendPingForPong(request, reply)`，将回包读取到指定对象。每个在途请求使用自己的目标对象。[收发与对象所有权](architecture.cn.md)

</details>

<details>
<summary><strong>跨项目共享协议模型</strong></summary>

共享协议项目与服务端处理器项目引用生成器。客户端只需引用共享程序集和运行库。[请求](../samples/LuminNet.Samples.Shared/Add.cs) · [静态处理器](../samples/LuminNet.Server/AddHandler.cs)

</details>

## 📊 基准测试

LuminNet 的同机 TCP 回显基准使用两个独立进程，通过一条回环连接测试两种并发度，每种三轮。图中给出吞吐与 P99 往返延迟的三轮中位数。

| 测试机器 | 配置 |
| --- | --- |
| CPU 与系统 | Intel Core i7-13650HX · Windows x64 |
| 运行时 | .NET 10.0.9 · Workstation GC · 关闭分层编译 |
| 工作负载 | 每轮预热 2,048 次，测量 20,000 次 |
| 被测实现 | 接口协议生成的 `session.Echo().RoundTripAsync(id)` |

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="assets/benchmarks/tcp-echo-dark.svg">
  <img alt="1 和 32 在途 RPC 的 TCP 回显吞吐与 P99 延迟中位数" src="assets/benchmarks/tcp-echo-light.svg" width="100%">
</picture>

[基准方法与原始数据](../benchmarks/LuminNet.RpcBenchmark/README.md) · [微基准及 Gate RTT](../benchmarks/LuminNet.Benchmark/README.md)

## 📚 文档

| | 指南 | 内容 |
| :---: | --- | --- |
| 🚀 | [入门](getting-started.md) | 安装候选包、从源码构建、运行 TCP 和 KCP 示例 |
| 🧭 | [架构](architecture.cn.md) | 收发、转发、分发和对象所有权 |
| 📡 | [线协议](protocol.md) | v2 帧头、操作码和迁移 |
| 🧰 | [生成器诊断与 CodeFix](diagnostics.md) | LUMIN001–LUMIN012 和 IDE 修复 |
| 🛡️ | [安全](../SECURITY.md) | 部署边界、默认限额和私有报告 |
| 🧪 | [工程验证](validation.md) · [Fuzz](fuzzing.md) | CI、覆盖率和语料回放 |
| 📁 | [项目结构](repository-layout.md) | 解决方案分组、构建设置和项目职责 |
| 📦 | [发布](releasing.md) · [变更记录](../CHANGELOG.md) | 候选包验证和可信发布 |

## 🧩 发行包

| 包 | 用途 |
| --- | --- |
| `LuminNet` | 网络运行库与 KCP 伴随程序集。纯转发 Gate 只需要此包。 |
| `LuminNet.Generator` | 协议源生成器与 Roslyn IDE 修复。 |

## 🤝 参与贡献

构建、测试和提交流程见 [贡献指南](../CONTRIBUTING.md)。

## 💖 致谢

[LuminPack](https://github.com/TheLight-233/LuminPack) 提供序列化，[LuminTask](https://github.com/TheLight-233/LuminTask) 提供异步任务，[LuminKcp](https://github.com/TheLight-233/LuminKcp) 提供 KCP 核心。[第三方组件记录](../THIRD-PARTY-NOTICES.md)

## 📄 许可证

[MIT](../LICENSE)
