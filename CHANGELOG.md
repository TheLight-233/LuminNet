# 更新记录

## 2.0.0-rc.1

### 协议与运行时

- 引入 v2 帧头和独立的请求、响应、错误、转发、心跳种类。所有参与方一并升级。
- 生成强类型 codec 与分发，Gate 保留原始 payload 并重映射 RPC ID。生成期间检测到操作码冲突会报告 LUMIN010。
- 明文 TCP 支持发送合批和背压。收包复用预读窗口，支持同连接反向 RPC 和回包对象复用。
- 增加等待 handler 的缓冲区容量上限，以及按会话和路由决定 Gate 是否转发的回调。

### 构建与发行

- 发布独立的运行时包及生成器包，包含 KCP 伴随程序集、IDE CodeFix、Portable PDB 和 Source Link。
- 加入跨系统测试、覆盖率、确定性 fuzz、libFuzzer、结构化基准输出和候选包外部消费验证。

参见[迁移与线协议](docs/protocol.md)和[安全策略](SECURITY.md)。
