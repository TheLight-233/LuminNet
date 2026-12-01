# LuminNet

LuminNet supplies asynchronous TCP, WebSocket and KCP networking, typed RPC and Gate routing for .NET. This package contains the runtime and the KCP companion binary. It targets .NET 8, .NET 9, .NET 10, .NET 11 and .NET Standard 2.1.

In projects that declare or handle protocol models, reference the matching `LuminNet.Generator` package and add a direct `LuminPack` `2.0.0-rc.2` reference so it can generate the serializers in your assembly. For independent static RPC handlers, pass the generated `RpcHandlers.All` to the listener. Attribute-based protocols use `LuminNetRuntime.Initialize()`. A forwarding-only Gate can use this runtime package by itself.

Update clients, gateways and servers together for the 2.0 wire format. [Quick start](https://github.com/TheLight-233/LuminNet#-quick-start) · [Wire protocol](https://github.com/TheLight-233/LuminNet/blob/main/docs/protocol.md) · [Security](https://github.com/TheLight-233/LuminNet/blob/main/SECURITY.md)
