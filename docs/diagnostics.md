# 生成器诊断与 IDE 修复

引用 `LuminNet.Generator` 后，兼容的 Roslyn IDE 可以对三项声明诊断提供 CodeFix，并支持批量应用同一诊断的修复。编译器命令行会报告诊断，交互式修复在 IDE 或 Roslyn 工作区中执行。

| 诊断 | 原因 | 处理 |
| --- | --- | --- |
| LUMIN001 | 类型级 handler 缺少 `partial` | Quick Fix 补齐 `partial`。 |
| LUMIN002 | 缺少匹配的 `Handle` 实现 | 实现类型级 `public static partial LuminTask Handle(Session, Request[, Reply])`，并写入业务处理。 |
| LUMIN003 | 方法级 handler 为实例方法 | Quick Fix 在方法体可以静态编译、无接口实现且工作区内无现有调用时添加 `static`。 |
| LUMIN004 | 方法返回类型不适用 | 同步 handler 用 `void`，异步 handler 用非泛型 `LuminTask`。 |
| LUMIN005 | 参数数量或消息类型不匹配 | 根据特性参数调整请求与响应方法签名。 |
| LUMIN006 | 方法首参数不是 `Session` | 使用 `LuminNet.Session` 作为首参数。 |
| LUMIN007 | 生成代码无法访问方法 | Quick Fix 在声明可以编译时调整为 `internal`。 |
| LUMIN008 | 重复处理同一请求与响应组合 | 保留唯一处理器。 |
| LUMIN009 | 请求类型与响应类型相同 | 使用两个独立的协议类型。 |
| LUMIN010 | 两个协议声明得到同一操作码 | 协同重命名模型并更新双方。 |
| LUMIN011 | 方法使用不受支持的签名 | 方法必须非泛型且按值返回。同步方法可接受 `ref` 或 `in`；结构体回包用 `ref`。 |
| LUMIN012 | 类型级 handler 形态不受支持 | 使用非泛型顶级类型；结构体回包改用方法级 handler。 |
| LUMIN013 | 接口协议的签名、模型或生成名冲突 | 根据声明位置的说明修正接口后重新编译。 |
| LUMIN014 | 独立协议声明、默认路由或客户端重载有误 | 检查可编码字段、唯一的 RPC 回包类型、默认路由别名和生成的方法名。 |
| LUMIN015 | 独立消息或 RPC 处理方法签名有误，或缺少共享协议生成器 | 请求放在首位或 `Session` 之后。单向处理返回 `void` 或非泛型任务；RPC 返回声明的响应或填回包参数。 |
| LUMIN016 | 两个独立处理器绑定了同一操作码 | 根据诊断中的两个方法区分重复处理或操作码冲突。同一类型可以各有一个单向和一个 RPC 处理器。 |

接口写法也使用 LUMIN003 检查静态方法，使用 LUMIN007 检查方法可见性，两项诊断均可触发相应的 IDE 修复。

旧特性协议的单向方法接受 `(Session, Request)`。RPC 方法接受 `(Session, Request, Reply)`。类型级写法由生成器补充 partial 方法的声明部分，业务侧提供实现部分。CodeFix 测试将 IDE 编辑应用到真实 Roslyn 文档，再运行同一生成器确认诊断消失。
