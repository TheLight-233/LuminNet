# 安全策略 / Security policy

## 私有报告 / Private reporting

请通过 GitHub 私有漏洞报告提交影响版本、受影响的传输与部署拓扑、观察到的行为和诊断记录。报告前请移除凭据、会话令牌和业务数据。通过同一私有报告跟踪确认、修复和披露时间。

Please use GitHub private vulnerability reporting. Include affected versions, transports and deployment topology, observed behavior, and sanitized diagnostic evidence. Use the same private report to coordinate the fix and disclosure. [Report privately](https://github.com/TheLight-233/LuminNet/security/advisories/new)

当前修复目标是 2.0 候选系列。LuminNet v1 与 v2 需要分别测试，升级时同步更新所有连接端点和 Gate。

## 部署边界

- 将会话认证、用户态授权和业务消息校验放在应用层或受信任的入口。LuminNet 帧头和 RPC ID 提供分发与关联。KCP 的源地址检查属于传输层过滤。
- TCP、普通 WebSocket 和 KCP 的示例都在回环运行。跨不受信任链路时，TCP 和 WebSocket 应通过经过验证的 TLS 入口，KCP 应置于受信任网络或加密隧道中。WebSocket 服务端依赖 `HttpListener`。
- Gate 在收到转发帧时调用 `LuminNetwork.AuthorizeForwarding`。运行时默认保留已有的按会话查路由行为。对外入口应配置回调，结合应用已认证的会话身份与明确的后端别名。回调同步执行，应快速返回，避免外部 I/O。应用应自行管理身份与断连清理。
- 在入口限制 TCP 和 WebSocket 连接数、接收速率以及空闲连接。在业务端配置序列化约束与消息大小预算。帧长度限制覆盖传输 payload，业务对象解码仍受模型和 LuminPack 配置影响。
- 通过有界的 RPC 超时和心跳回收连接。使用连接负载、拒绝计数及超时日志调试容量。避免在转发回调和业务日志中输出敏感消息。

## 默认容量

| 设置 | 默认值 | 生效范围 |
| --- | ---: | --- |
| `MaxPayloadLength` | 4 MiB | 各传输接收及发送的帧 payload |
| `MaxKeyLength` | 1 KiB | 转发键的严格 UTF-8 字节数 |
| `MaxConcurrentHandlers` | 1 | 每会话正在处理的业务方法 |
| `MaxQueuedHandlers` | 128 | 每会话等待的业务帧 |
| `MaxQueuedHandlerBytes` | 16 MiB | 每会话等待帧的实际池数组容量 |
| `MaxPendingRpcs` | 4096 | 每会话的出站在途 RPC |
| `MaxQueuedSendBytes` | 16 MiB | 每会话明文 TCP 发送队列的额外字节 |
| `MaxKcpSessions` | 4096 | 每个 KCP 监听器接收的会话 |
| `KcpValidateSourceAddress` | 启用 | KCP 会话的源 IP 校验 |
| `RpcTimeout` | 零，关闭 | 每次发送完成后的回包等待 |
| `HeartbeatInterval` / `HeartbeatTimeout` | 15 秒 / 60 秒 | 全局心跳轮询 |

超限和解析边界由[单元测试与 fuzz](docs/validation.md)覆盖。依赖更新和候选包构建使用锁定还原与 NuGet 漏洞审计，GitHub CodeQL 对生产代码和生成代码执行静态分析。
