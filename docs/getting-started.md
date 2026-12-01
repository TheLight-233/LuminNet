# Getting started / 入门

[English README](../README.md) · [中文 README](README.cn.md)

## Build from source / 从源码构建

Install the .NET 10 SDK and run these commands from the repository root. 从仓库根目录执行锁定还原、Release 构建与测试。

```bash
dotnet restore LuminNet.sln --locked-mode
dotnet build LuminNet.sln -c Release --no-restore -warnaserror
dotnet test LuminNet.sln -c Release --no-build --no-restore
```

In a separate SDK-style consumer project, use these project references if you want to work from a source checkout. The matching LuminPack package generates serializers in the consumer. 直接引用源码时，协议端点仍需要 LuminPack。

```xml
<ItemGroup>
  <ProjectReference Include="path/to/LuminNet/src/LuminNet.Core/LuminNet.Core.csproj" />
  <ProjectReference Include="path/to/LuminNet/src/LuminNet.Generator/LuminNet.Generator.csproj"
                    OutputItemType="Analyzer"
                    ReferenceOutputAssembly="false" />
  <PackageReference Include="LuminPack" Version="2.0.0-rc.2" />
</ItemGroup>
```

## Install a candidate / 安装候选包

Download the packages from a validated workflow run or use the local release script. Register the package directory as a NuGet source and use the package references in the README. 下载已验证的候选产物，或按发布指南在本机打包。将 `packages/` 目录设为 NuGet 源，然后使用 README 中的包引用。[Release workflow](https://github.com/TheLight-233/LuminNet/actions/workflows/release.yml) · [发布指南](releasing.md)

## Run the examples / 运行示例

The following complete `Program.cs` starts a TCP listener and a client in the same process. 下面的完整示例可以直接作为 `Program.cs` 运行。发送一次单向消息后，客户端等待 RPC 回包。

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

For the separate KCP examples, start the server, Gate and client in three terminals in that order. 要运行独立的 KCP 示例，在三个终端按以下顺序启动。服务端监听回环端口 7777，Gate 监听 8080。

```bash
dotnet run --project samples/LuminNet.Server/LuminNet.Server.csproj
dotnet run --project samples/LuminNet.Gate/LuminNet.Gate.csproj
dotnet run --project samples/LuminNet.Client/LuminNet.Client.csproj
```

Set a positive `LuminNetwork.RpcTimeout` when requests need a response deadline. Subscribe to `OnConnected`, `OnDisconnected`, and `OnError` for application lifecycle and diagnostics. Call `Shutdown()` when the process stops. [Security and defaults](../SECURITY.md)
