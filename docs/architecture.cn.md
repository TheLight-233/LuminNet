# LuminNet 架构

[English](architecture.md)

## 接口服务与收发核心

接口继承 `IRpcService` 后，生成器在共享项目中生成业务客户端和监听器绑定。监听器持有只读的操作码分发表，同一进程的不同监听器可绑定不同实现。定宽标量和位置记录逐字段按小端序写入。明文 TCP 直连时，256 字节以内的定宽 payload 与帧头在栈上编码，随即进入会话发送批次。

完整请求已在读取窗口中、且有可用 handler 时，直接借用该窗口同步解码。排队、跨读取边界的帧和 Gate 转发继续独立持有缓冲区。会话内的在途 RPC 使用线性探测表，按完整 ID 校验，删除时后移仍需要该探测路径的条目。写入和回包的完成回调随操作对象跨线程复用，释放回包和槽位后再唤醒调用方。

## 特性协议的收发与转发

三个传输共用支持预读的帧读取器。协议不超过 8 条时，生成器用短 `switch` 直接跳到对应的解码方法。协议超过 8 条时，生成器预先计算桶边界和有序操作码，入口验证完整操作码后调用对应的强类型方法。每条路由单独解码，`NoInlining` 将消息局部变量限制在选中的方法中。路由表和业务代码的静态占用随业务数增长。短类型名沿用 1.x 的哈希规则；同一协议程序集里相互冲突的收发声明在编译时报告 `LUMIN010`。客户端和服务端应从同一份模型生成协议，示例的 Client 和 Server 引用同一个协议 DLL。端点处理外部模型时，在该端点的源码中用程序集特性声明 LuminPack 的分析根。LuminPack 在消费程序集为这些模型生成读写代码。纯 Gate 透传字节，无需声明根。

```csharp
using LuminPack.Attribute;

[assembly: LuminPackable(typeof(Request))]
[assembly: LuminPackable(typeof(Response))]
```

生成器在协议程序集中发出实现 `ILuminNetCodec<T>` 的无状态结构体。泛型收发路径通过 `default(TCodec)` 调用具体类型的 LuminPack 方法。发送时从池中租用一个 `LuminBufferWriter`，预留帧头，把对象追加到同一 writer，回填长度。明文 TCP 空闲时立即发送，竞争写入的小帧合并进 16 KiB 的发送批次，复制后即可归还 writer。更大的帧单独排队，借用 writer 或转发帧的原缓冲区直到套接字写完成。TLS、KCP 和 WebSocket 写完后归还 writer。收到请求时，LuminPack 通过 `Deserialize(payload, ref request)` 填充租用的对象，并核对消费的字节数。业务方法可以在自身的 `await` 期间持有请求，返回后应释放对它和嵌套可变对象的引用。服务端响应类默认新建；实现 `ILuminNetResettable` 并在 `Reset()` 中清空业务状态即可复用。

Gate 通过目标会话别名定位后端，为转发请求分配后端连接上的 RPC ID。收到响应后，它恢复客户端原来的 ID 并转发原始 payload。两个方向都只重写帧头。纯 Gate 只需引用运行库，示例可独立于业务模型编译。无法找到路由或处理器时，RPC 调用方收到 `IOException`。

每个会话默认按到达顺序处理业务方法，异步 handler 等待期间，读循环仍可接收回包和心跳。在同一连接上发起反向 RPC 时，远端 handler 可以完成本次请求。提高 `MaxConcurrentHandlers` 允许同一会话的 handler 交错执行。队列同时受帧数和实际租用缓冲区容量限制。队列满时拒绝新 RPC，单向消息溢出则关闭连接。帧写完后开始计算回包等待时限。超时、断连和正常响应竞争同一个完成状态，迟到或重复的响应由读循环回收。默认值和部署边界见[安全策略](../SECURITY.md)。

### 线协议与迁移

2.0 使用新帧头，客户端、Gate 和服务端需要一起升级。每帧前 16 字节依次是 ASCII `LN`、版本字节 `2`、种类字节、32 位 opcode、32 位 RPC ID 和 32 位 payload 字节数。所有多字节整数均为小端序。仅转发请求和转发消息在帧头与 payload 之间携带 `[int32 UTF-8 字节数][路由键]`，这些字节不计入 payload 长度。单向消息和心跳的 RPC ID 为零。

| 种类字节 | 帧 |
| --- | --- |
| 1、2、3 | 单向消息、RPC 请求、RPC 响应 |
| 4、5 | 转发单向消息、转发 RPC 请求 |
| 6、7、8 | Ping、Pong、RPC 失败 |

升级时重新编译所有协议项目和生成器。LuminPack 固定为 `2.0.0-rc.2`，序列化选项随模型或程序集的 `LuminPackOption` 编译，替代原先的 `SetSerializeOption`。端点需要一致的序列化配置。手写分发器改接新的 `RegisterDispatch`，它接收操作码、RPC ID 和仅在同步调用期间有效的 payload span。原先 Gate 的 `RegisterForwardedRpcDispatch` 注册可删除。低级 `WriteRpcAsync` 用于发请求，写响应使用 `WriteResponseAsync`。业务层通过生成的 `Send…` 方法收发即可。
