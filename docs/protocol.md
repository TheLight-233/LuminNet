# v2 线协议与兼容性

## 帧头

LuminNet 把 TCP、二进制 WebSocket 和 KCP 适配为字节流。接收器允许任意分片与粘连。WebSocket 的应用层帧可以跨多个二进制片段。所有多字节整数均为小端序。

| 字节偏移 | 大小 | 内容 |
| ---: | ---: | --- |
| 0 | 2 | ASCII `LN` |
| 2 | 1 | 版本 `2` |
| 3 | 1 | 帧种类 |
| 4 | 4 | 有符号 32 位操作码。业务帧和错误帧要求非负。 |
| 8 | 4 | 有符号 32 位 RPC ID。在同一方向的待定表中唯一，零保留给单向消息和心跳。 |
| 12 | 4 | 有符号 32 位 payload 字节数，范围为零至本机配置上限。 |

| 种类 | 帧 | 操作码 | RPC ID | 附加数据 |
| ---: | --- | --- | --- | --- |
| 1 | Message | 请求类型对应的操作码 | 0 | payload |
| 2 | Request | 请求和响应类型对应的操作码 | 非零 | payload |
| 3 | Response | 响应类型对应的操作码 | 非零 | payload |
| 4 | ForwardMessage | 同 Message | 0 | 转发键、payload |
| 5 | ForwardRequest | 同 Request | 非零 | 转发键、payload |
| 6 | Ping | 0 | 0 | 空 |
| 7 | Pong | 0 | 0 | 空 |
| 8 | Error | 请求的操作码 | 非零 | 空 |

转发键是 4 字节正整数长度加严格 UTF-8 数据。长度按字节计，必须大于零且不超过 `MaxKeyLength`。转发键和其长度字段均在 payload 之前，字节数独立计算。Ping、Pong 和 Error 的 payload 长度必须为零。接收端验证头部后才按长度租用 payload 缓冲区。

## 操作码与 Gate

旧特性协议的操作码基于请求和响应类型的短名，通过运行时和生成器共享的哈希实现得出。在协议双方使用相同的模型、类型名和 LuminPack 选项。生成期间遇到协议操作码碰撞会报 `LUMIN010`。重命名参与操作码计算的类型会改变线上操作码。跨端点升级需要同时部署。

Gate 按路由键查询会话别名，转发时将帧种类转换为普通请求或单向消息。转发 RPC 使用后端会话分配的 RPC ID，回包再映射到客户端的原 ID。Gate 可以完全通过包布局读取头部并中继业务 payload。搭配[安全策略](../SECURITY.md)配置入口及路由授权。

## 独立消息、RPC 与默认路由

共享项目中的 `Request` 和 `Response` 是实际编码和解码的类型。`IMessage` 开启单向发送，`IRpc<Response>` 开启等待回包的 RPC。原例中同一个 `Request` 用于两种发送，因此同时实现两个库接口。只需要一种时写对应的一个接口即可。

```csharp
[LuminNetAutoSwitching("Server")]
public class Request : IMessage, IRpc<Response> { public int ID; }
public class Response { public int ID; }

public static class RequestHandler
{
    public static void LogRequest(Request message) => Console.WriteLine(message.ID);
    public static void Query(Request request, Response response) => response.ID = request.ID + 1000;
}
```

| 客户端 | 传字段 | 传请求实例 |
| --- | --- | --- |
| 单向消息 | `await session.SendRequest(322)` | `await session.Send(request)` 或 `await session.SendRequest(request)` |
| RPC | `Response r = await session.RequestAsync(1000)` | `await session.SendRpc(request)` 或 `await session.RequestAsync(request)` |

单向发送完成表示本地帧已写出。RPC 完成时返回服务端的回包。共用方法 `Send` 和 `SendRpc` 按请求的具体类型绑定；引用协议命名空间即可使用。迁移期间如果也引入了旧协议的同名字段重载，可传具体请求实例来选择协议。

`[LuminNetAutoSwitching("Server")]` 来自 `LuminNet.Attribute`。省略 `route` 时，生成的客户端向当前连接上的 Gate 请求转发到别名 `Server`。Gate 用 `LuminNetwork.Connect("Server", ...)` 建立带别名的后端连接，检查 `AuthorizeForwarding` 后转发，RPC 回包经 Gate 返回。传 `route: "World"` 只覆盖本次目的地，传 `route: null` 交给当前连接的对端处理。省略特性时默认直达。默认路由作为可选参数编译进调用方，修改后重新编译客户端。

协议可以使用位置记录，也可以使用有公开无参构造和公开可写字段或自动属性的普通结构体或类。位置记录按构造参数顺序编码，普通模型按存储成员顺序编码。字段顺序、类型或含义发生变化时，通信双方应同时更新。类协议的解码会创建对象，有热路径分配要求时可使用定宽字段的结构体。

服务端可以将业务方法放在以 `Handler` 或 `Handlers` 结尾的静态类中。生成器按协议参数和回包签名绑定类中自定义名称的 `public static` 普通方法。自定义名称的辅助方法可设为 `private` 或 `internal`。原有 `Handle` 约定在可访问的非泛型类型中也可使用。改服务端方法名只会改变生成代码的调用目标，客户端方法名与线上操作码均由协议决定。

每种消息的单向和 RPC 入口各自只能绑定一次。同步 RPC 可返回响应、通过 `ref` 或 `out` 写结构体回包，也可以直接填可变回包类的字段。异步方法按值接收请求，可返回 `Task<Response>`、`ValueTask<Response>` 或 `LuminTask<Response>`。单向方法返回 `void` 或这些任务的非泛型版本。需要连接信息时加首参数 `Session session`。

监听时传一次 `LuminNet.Generated.RpcHandlers.All`。这个表收集当前程序集中的静态处理器。共享项目生成客户端和编解码器，服务端项目生成分发表，两者都引用生成器。客户端项目只需引用共享程序集。单向消息的操作码由消息全限定名决定，RPC 的操作码由请求和响应的全限定名决定。

### 将独立协议的 payload 追加到已有缓冲区

```csharp
using var writer = new LuminPack.Utility.LuminBufferWriter(true);
var request = new Request { ID = 123 };
int offset = writer.CurrentIndex;
int length = RequestRpcProtocol.WriteRequest(writer, in request);
Request decoded = RequestRpcProtocol.ReadRequest(writer.GetSpan().Slice(offset, length));
```

`RequestRpcProtocol.WriteResponse(writer, in response)` 以同样方式追加回包。两个方法都返回追加的字节数，和网络路径使用同一生成的 codec。结果只包含 payload；帧头、RPC ID 和转发别名由网络发送路径添加。写入失败会恢复原有字节前缀并清理序列化器的操作状态。缓冲区由调用方独占，扩容后应重新获取 span。

## 接口协议

在共享项目中声明顶级、非泛型接口，直接继承 `IRpcService`。普通参数和返回值支持定宽整数、浮点数、布尔、字符、枚举、标量组成的位置 `record struct`、非空字符串、字节数组及 LuminPackable 模型。记录按公开构造参数顺序逐字段编码，不包含 CLR 对齐填充；共享项目中的 `Position(float X, float Y)` 占 8 字节。模型来自其他程序集时，在共享项目中为 LuminPack 声明程序集分析根。方法可以有多个参数或没有参数；第一个参数可以是由接收端注入的 `Session`。接口返回 `T`、`Task<T>`、`ValueTask<T>` 或 `LuminTask<T>` 时生成 RPC。返回 `void` 或上述任务的非泛型版本时生成单向消息。

`WorldRpc.Bind(implementation)` 构造不可变的分发表，传给 `Listen` 即绑定该监听器。`RpcService.Combine(a, b)` 合并接口并检查操作码冲突。客户端连接也可以通过 `ConnectAsync(protocol, host, port, ct, service)` 接收反向调用。已绑定接口的端点只分发该绑定中声明的操作。普通回包由调用者持有。RPC 客户端的可选取消令牌在发出前检查，并可取消本地回包等待；已经开始的写入会完成，远端业务可以继续。单向调用完成表示本地帧已经写出。

服务签名由全限定接口名、方法名、有序线上参数类型和实际回包类型组成。生成器以该签名派生请求及响应操作码。注入的会话、参数名、同步或异步的实现方式不参与签名。旧特性协议和接口协议使用同一 v2 帧头，迁移操作时应成对更新通信端点。

payload 按参数顺序写入。标量使用固定小端宽度，枚举使用底层整数宽度，布尔只接受 0 或 1。字符串、字节数组与模型均以 32 位小端字节数开头，分别携带严格 UTF-8、原始字节和 LuminPack 数据。解析要求字段及整个 payload 恰好消费完毕。定宽标量 RPC 可在预热后复用所有请求状态。字符串解码、返回独立数组及引用类型模型有各自的分配成本。

## 迁移

1. 让客户端、Gate、服务端一起升级到 v2，并用相同的生成器及模型重新编译。
2. 在模型或程序集上配置 LuminPack 的序列化选项。端点使用外部模型时，通过程序集级 `LuminPackable(typeof(Model))` 为 LuminPack 声明分析根。
3. 将手写派发迁移到 `RegisterDispatch`，在同步入口中完成传入 span 的读取或复制。将低级 RPC 回包迁移到 `WriteResponseAsync`，请求继续使用 `WriteRpcAsync`。
4. 服务端 handler 可以在等待期间持有请求。返回后，应释放对请求及其可变子对象的引用。回包解码复用时，每个目标对象同时只交给一次 RPC。
