---
name: luminnet
description: Write C# application code using LuminNet v2 for typed RPCs, one-way messages, static handlers, generated Session calls and Gate routing over TCP, KCP or WebSocket.
---

# Using LuminNet

Put the protocol in an assembly shared by client and server. Reference matching versions of `LuminNet` and `LuminNet.Generator` in the shared and handler projects. Set `PrivateAssets="all"` on the generator package. Reference the matching `LuminPack` package in protocol and handler projects that need its generated serializers. A client calling the shared assembly's generated methods needs the shared assembly, the runtime and a using directive for the protocol namespace.

## Write an independent protocol

Use `IRpc<TResponse>` for a reply, `IMessage` for one-way delivery, or both on one request. The shared type contains the actual wire fields. For a new fixed-width protocol, ordinary structs with public writable fields work well.

```csharp
using LuminNet;

public struct ScoreRequest : IMessage, IRpc<ScoreResponse> { public int Points; }
public struct ScoreResponse { public int Total; }
```

Put business-named `public static` entry points in a static class ending in `Handler` or `Handlers`. Each endpoint binds a message once per send mode. Private helpers can take the same request type. The original static `Handle` convention also works in accessible non-generic types.

```csharp
public static class ScoreHandler
{
    public static void Record(in ScoreRequest message) => System.Console.WriteLine(message.Points);
    public static void Query(in ScoreRequest request, ref ScoreResponse reply) => reply.Total = request.Points;
}
```

Bind the generated table on the listener and keep the connection alive for its intended lifetime. Here the server and client share the same process for a loopback example.

```csharp
using LuminNet;
using LuminNet.Enum;
using LuminNet.Generated;

LuminNetwork.Listen(NetworkProtocol.Tcp, "127.0.0.1", 9000, RpcHandlers.All);
using var session = await LuminNetwork.ConnectAsync(NetworkProtocol.Tcp, "127.0.0.1", 9000);
ScoreResponse reply = await session.ScoreAsync(42);
await session.Send(new ScoreRequest { Points = reply.Total });
```

The RPC name drops a trailing `Request` and adds `Async`. Pass fields directly, or pass a concrete instance to `SendRpc(request)`. A one-way message accepts `Send(request)` or `SendScoreRequest(points)`; awaiting it completes the local write. RPCs accept an optional cancellation token. Cancellation stops the local wait and can leave remote work in progress.

## Select the handler and route

For a caller-owned `LuminPack.Utility.LuminBufferWriter`, use `ScoreRequestRpcProtocol.WriteRequest(writer, in request)` or `WriteResponse(writer, in response)` on the same protocol class. Both append the wire payload and return its byte length. The network frame header and Gate alias are added by the transport. Keep each writer exclusive to its owner and reacquire its span after a write that can grow the buffer.

- A handler can take `Session` first when it needs the connection. A synchronous RPC may return the response, fill a struct through `ref` or `out`, or fill a mutable response class with a public parameterless constructor. Async handlers take parameters by value and may return `Task<T>`, `ValueTask<T>` or `LuminTask<T>`.
- For a direct call, omit routing on the protocol. To forward through a Gate, connect the client to the Gate, connect the Gate to the backend under an alias, and configure its `LuminNetwork.AuthorizeForwarding` callback. Set `[LuminNetAutoSwitching("Server")]` from `LuminNet.Attribute` on the shared request, or pass `route: "Server"` at the call site. A call with `route: null` goes to the connected peer.
- Keep request identity and field order consistent across endpoints. Structs with fixed-width scalars suit allocation-sensitive handlers. Decoding a string, byte array or class can allocate. Measure the chosen payload, transport and concurrency when reporting allocation guarantees.
- For existing `[LuminProtocol]` handlers or `IRpcService` contracts, preserve the project's binding model. Attribute-based endpoints use `LuminNetRuntime.Initialize()`; service interfaces generate a service-specific `Bind` method. Build the shared and receiving projects when diagnosing missing generated methods.

The repository has runnable examples of [the shared protocol](https://github.com/TheLight-233/LuminNet/blob/main/samples/LuminNet.Samples.Shared/Request.cs), [the server](https://github.com/TheLight-233/LuminNet/blob/main/samples/LuminNet.Server/RequestHandler.cs) and [the Gate](https://github.com/TheLight-233/LuminNet/blob/main/samples/LuminNet.Gate/Program.cs). Use the files at the revision matching the application's packages.
