# LuminNet.Generator

This package adds the LuminNet incremental source generator and Roslyn IDE code fixes. Implement `IMessage` for one-way delivery, `IRpc<TResponse>` for a reply, or both on the same shared request. In the server project, declare public static business methods in a static class ending in `Handler` or `Handlers`. The request and reply signatures select the routes. The `Handle` convention is also supported. Reference the generator in both projects to generate client calls and the server’s `RpcHandlers.All` binding. Clients can pass fields to the named methods or a request instance to `Send` and `SendRpc`. An optional `[LuminNetAutoSwitching("Server")]` selects a default Gate route.

Reference the matching `LuminNet` runtime and add a direct `LuminPack` `2.0.0-rc.2` reference in the same project. Use `PrivateAssets="all"` on the generator package reference so downstream projects can choose where to use it.

Compatible Roslyn IDEs offer declaration fixes for `LUMIN001`, `LUMIN003` and `LUMIN007`. [Protocol example](https://github.com/TheLight-233/LuminNet#-quick-start) · [Diagnostics](https://github.com/TheLight-233/LuminNet/blob/main/docs/diagnostics.md)
