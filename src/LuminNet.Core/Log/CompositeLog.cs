namespace LuminNet.Log;

/// <summary>Fans out to multiple loggers.</summary>
public sealed class CompositeLog : ILog
{
    private readonly ILog[] _loggers;
    public CompositeLog(params ILog[] loggers) => _loggers = loggers;
    public void Log(string message)        { foreach (var l in _loggers) l.Log(message); }
    public void LogWarning(string message) { foreach (var l in _loggers) l.LogWarning(message); }
    public void LogError(string message)   { foreach (var l in _loggers) l.LogError(message); }
}