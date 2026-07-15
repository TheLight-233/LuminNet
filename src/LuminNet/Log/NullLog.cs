namespace LuminNet.Log;

/// <summary>Discards all messages. Use when logging is not needed.</summary>
public sealed class NullLog : ILog
{
    public static readonly NullLog Instance = new();
    private NullLog() { }
    public void Log(string message) { }
    public void LogWarning(string message) { }
    public void LogError(string message) { }
}