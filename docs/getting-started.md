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

The README's TCP sample is a complete `Program.cs`. The separate KCP examples start the server, Gate, and client in that order. Run them in three terminals. The server listens on loopback port 7777 and the Gate listens on port 8080. README 的 TCP 示例可直接运行。KCP 示例请在三个终端按以下顺序启动，服务端监听回环端口 7777，Gate 监听 8080。

```bash
dotnet run --project samples/LuminNet.Server/LuminNet.Server.csproj
dotnet run --project samples/LuminNet.Gate/LuminNet.Gate.csproj
dotnet run --project samples/LuminNet.Client/LuminNet.Client.csproj
```

Set a positive `LuminNetwork.RpcTimeout` when requests need a response deadline. Subscribe to `OnConnected`, `OnDisconnected`, and `OnError` for application lifecycle and diagnostics. Call `Shutdown()` when the process stops. [Security and defaults](../SECURITY.md)
