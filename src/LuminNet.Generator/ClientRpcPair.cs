namespace LuminNetGenerator;

public record struct ClientRpcPair(
    string MessageTypeFqn,
    string ResponseTypeFqn,
    string MessageShortName,
    string ResponseShortName,
    string? TargetServer,       // null → no forwarding (or falls back to type-level default)
    bool   IsResponseStruct);   // true if ResponseType is a value type (struct)

// 消息类型的可访问成员（用于生成按字段传参的Send重载）
public record struct MessageMember(string Name, string TypeFqn);

public record struct ClientMessageInfo(
    string TypeFqn,
    string ShortName,
    System.Collections.Immutable.ImmutableArray<MessageMember> Members,
    string? TargetServer,      // per-message forwarding key (from [LuminNetMessage])
    string? DefaultTargetServer); // type-level default (from [LuminNetAutoSwitching])
