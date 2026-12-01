<div align="center">

# ✨ LuminNet

**Source-generated networking and RPC for .NET**

*TCP · WebSocket · KCP · Gate routing*

[![CI](https://github.com/TheLight-233/LuminNet/actions/workflows/ci.yml/badge.svg)](https://github.com/TheLight-233/LuminNet/actions/workflows/ci.yml)
[![Fuzzing](https://github.com/TheLight-233/LuminNet/actions/workflows/fuzz.yml/badge.svg)](https://github.com/TheLight-233/LuminNet/actions/workflows/fuzz.yml)
[![CodeQL](https://github.com/TheLight-233/LuminNet/actions/workflows/codeql.yml/badge.svg)](https://github.com/TheLight-233/LuminNet/actions/workflows/codeql.yml)
[![License](https://img.shields.io/github/license/TheLight-233/LuminNet?style=flat-square&label=License)](LICENSE)
[![Stars](https://img.shields.io/github/stars/TheLight-233/LuminNet?style=flat-square&logo=github&label=Stars)](https://github.com/TheLight-233/LuminNet/stargazers)

![.NET](https://img.shields.io/badge/.NET-8%20%7C%209%20%7C%2010%20%7C%2011-512BD4?style=flat-square&logo=dotnet&logoColor=white)
![.NET Standard](https://img.shields.io/badge/.NET%20Standard-2.1-512BD4?style=flat-square&logo=dotnet&logoColor=white)

**English** · [简体中文](docs/README.cn.md)

[Quick Start](#-quick-start) ·
[.NET Features](#-net-features) ·
[A Quick Tour](#-a-quick-tour) ·
[Documentation](#-documentation) ·
[Benchmarks](#-benchmarks) ·
[Packages](#-packages)

</div>

---

**LuminNet** is a .NET networking library for real-time applications and game servers. Define a request once, write a static server method, and call it over TCP, binary WebSocket or KCP. A Gate can relay the same request to a named backend.

## 🌟 .NET features

<table>
<tr>
<td width="50%" valign="top">

### ⚡ Generated RPC

Roslyn generates typed request and response methods, receive dispatch, and calls to LuminPack codecs. Compile-time diagnostics identify overlapping routes and invalid handler declarations.

</td>
<td width="50%" valign="top">

### ♻️ Reusable receive objects

Decode replies into an existing object and let eligible handlers reuse request and response instances. The protocol guide describes object ownership and reuse boundaries.

</td>
</tr>
<tr>
<td valign="top">

### 🌐 Three transports

TCP, binary WebSocket, and KCP share the same frame format. Handlers use the same generated API for each transport.

</td>
<td valign="top">

### 🔗 Gate routing

A forwarding-only Gate reads frame metadata, maps RPC IDs, and relays the payload. Applications can authorize routes by session and alias.

</td>
</tr>
<tr>
<td valign="top">

### 🛡️ Bounded queues

Per-session limits cover pending RPCs, waiting handler buffers, and queued plaintext TCP writes. Heartbeats and response timeouts help manage connection lifetimes.

</td>
<td valign="top">

### 🧰 IDE support

The generator reports declaration errors at their source. Compatible IDEs offer code fixes for partial types, static handlers, and visibility.

</td>
</tr>
</table>

## 📦 Installation

> [!IMPORTANT]
> This README documents LuminNet 2.0. Build the candidate locally or obtain it from the release workflow. Deploy the v2 client, Gate, and server together because v2 changes the wire format.

Add the candidate directory as a NuGet source. Projects with protocol models or handlers reference the runtime, generator, and LuminPack. [Build from source and obtain candidates](docs/getting-started.md)

```xml
<ItemGroup>
  <PackageReference Include="LuminNet" Version="2.0.0-rc.1" />
  <PackageReference Include="LuminNet.Generator" Version="2.0.0-rc.1" PrivateAssets="all" />
  <PackageReference Include="LuminPack" Version="2.0.0-rc.2" />
</ItemGroup>
```

The runtime targets `net8.0`, `net9.0`, `net10.0`, `net11.0`, and `netstandard2.1`. Use the .NET 11 SDK to build the repository.

## 🚀 Quick Start

For AI coding assistants, copy the `skills/luminnet` folder into your assistant’s skill directory. It covers writing protocols, binding static handlers and using generated client and Gate APIs. [LuminNet skill](skills/luminnet/SKILL.md)

A shared `Request` can be sent as a one-way message or as an RPC returning `Response`. This complete `Program.cs` sends one of each and prints `322` and `2000`.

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

## 🧭 A Quick Tour

<details>
<summary><b>📡 Define the shared protocol and the server methods</b></summary>

`IMessage` enables one-way sends. `IRpc<Response>` pairs the request with its reply. Put the two models in the shared project and the handler in the server project.

```csharp
public class Request : IMessage, IRpc<Response> { public int ID; }
public class Response { public int ID; }

public static class RequestHandler
{
    public static void LogRequest(Request message) => Console.WriteLine(message.ID);
    public static void Query(Request request, Response response) => response.ID = request.ID + 1000;
}
```

</details>

<details>
<summary><b>📨 Send fields or a request instance</b></summary>

On a connected session, a one-way send completes after the local write. An RPC completes when the reply arrives.

```csharp
await session.SendRequest(322);
Response response = await session.RequestAsync(1000);
Console.WriteLine(response.ID); // 2000
```

If you already have a request, the client can infer its response type.

```csharp
var request = new Request { ID = 7 };
await session.Send(request);
Response response = await session.SendRpc(request);
Console.WriteLine(response.ID); // 1007
```

</details>

<details>
<summary><b>🔗 Forward through a Gate</b></summary>

On the Gate, connect the backend under the alias `Server` and listen for clients.

```csharp
LuminNetwork.AuthorizeForwarding = (_, route) => route == "Server";
LuminNetwork.Connect("Server", NetworkProtocol.Tcp, "127.0.0.1", 9000);
LuminNetwork.Listen(NetworkProtocol.Tcp, "127.0.0.1", 8080);
LuminNetwork.KeepAlive();
```

The client connects to the Gate and selects the backend. Add `[LuminNetAutoSwitching("Server")]` to the shared request to make that route the default.

```csharp
using var gate = await LuminNetwork.ConnectAsync(NetworkProtocol.Tcp, "127.0.0.1", 8080);
Response response = await gate.RequestAsync(1000, route: "Server");
```

</details>

<details>
<summary><b>✍️ Append a payload to an existing buffer</b></summary>

The generated writer returns the number of payload bytes appended. Use the offset and length to read back just that request.

```csharp
using var writer = new LuminPack.Utility.LuminBufferWriter(true);
var request = new Request { ID = 123 };
int start = writer.CurrentIndex;
int length = RequestRpcProtocol.WriteRequest(writer, in request);
Request decoded = RequestRpcProtocol.ReadRequest(writer.GetSpan().Slice(start, length));
```

</details>

<details>
<summary><b>♻️ Reuse a reply in an attribute-based protocol</b></summary>

Give each in-flight RPC its own destination. The attribute-based Echo example decodes into the supplied object and reuses its byte array. [Echo protocol](tests/LuminNet.Tests/ProtocolTests.cs)

```csharp
var request = new Echo { Id = 7, Data = new byte[128] };
var destination = new EchoReply { Data = new byte[128] };
EchoReply reply = await session.SendEchoForEchoReply(request, destination);
```

</details>

## 📊 Benchmarks

The two-process LuminNet TCP echo benchmark uses one loopback connection, two concurrency levels, and three rounds per scenario. The bars show median throughput and P99 round-trip latency.

| Test machine | Setup |
| --- | --- |
| CPU and OS | Intel Core i7-13650HX · Windows x64 |
| Runtime | .NET 10.0.9 · Workstation GC · tiered compilation disabled |
| Workload | 2,048 warmups and 20,000 measured replies per round |
| Implementation | Generated `session.Echo().RoundTripAsync(id)` service call |

<picture>
  <source media="(prefers-color-scheme: dark)" srcset="docs/assets/benchmarks/tcp-echo-dark.svg">
  <img alt="Median TCP echo throughput and P99 latency at 1 and 32 in-flight requests" src="docs/assets/benchmarks/tcp-echo-light.svg" width="100%">
</picture>

[Raw runs and methodology](benchmarks/LuminNet.RpcBenchmark/README.md) · [BenchmarkDotNet and Gate RTT](benchmarks/LuminNet.Benchmark/README.md)

## 📚 Documentation

| | Guide | Topics |
| :---: | --- | --- |
| 🚀 | [Getting started](docs/getting-started.md) | Candidate install, source build, and the TCP and KCP examples |
| 🧭 | [Architecture](docs/architecture.md) | Dispatch, framing, forwarding, and object lifetimes |
| 📡 | [Wire protocol](docs/protocol.md) | v2 header, opcodes, and migration |
| 🧰 | [Diagnostics and code fixes](docs/diagnostics.md) | LUMIN001–LUMIN016 and IDE actions |
| 🛡️ | [Security](SECURITY.md) | Deployment boundaries, default limits, and private reporting |
| 🧪 | [Validation](docs/validation.md) · [Fuzzing](docs/fuzzing.md) | CI, coverage, and corpus replay |
| 📁 | [Repository layout](docs/repository-layout.md) | Solution folders, build properties, and project roles |
| 📦 | [Releasing](docs/releasing.md) · [Changelog](CHANGELOG.md) | Candidate validation and trusted publishing |

## 🧩 Packages

| Package | Role |
| --- | --- |
| `LuminNet` | Runtime and the KCP companion assembly. This is the only LuminNet package a forwarding-only Gate needs. |
| `LuminNet.Generator` | Protocol source generator and Roslyn IDE fixes. |

## 🤝 Contributing

See [CONTRIBUTING.md](CONTRIBUTING.md) for build, test, and contribution instructions.

## 💖 Acknowledgements

LuminNet uses [LuminPack](https://github.com/TheLight-233/LuminPack) for serialization, [LuminTask](https://github.com/TheLight-233/LuminTask) for async operations, and [LuminKcp](https://github.com/TheLight-233/LuminKcp) for KCP. [Third-party notices](THIRD-PARTY-NOTICES.md)

## 📄 License

[MIT](LICENSE)
