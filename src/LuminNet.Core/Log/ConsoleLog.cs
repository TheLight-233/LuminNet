namespace LuminNet.Log;

/// <summary>Writes colored output to Console. Used on .NET by the generated LuminNetLog.</summary>
public sealed class ConsoleLog : ILog
{
    // Console color is process-global state; serialize the color-set + write + reset
    // so concurrent log calls from different threads never bleed colors into each other.
    private static readonly object _gate = new();

    private readonly string _prefix;
    public ConsoleLog(string prefix = "[LuminNet]") => _prefix = prefix;

    public void Log(string message)
    {
        lock (_gate)
        {
            Console.ForegroundColor = ConsoleColor.Cyan;
            Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {_prefix} {message}");
            Console.ResetColor();
        }
    }

    public void LogWarning(string message)
    {
        lock (_gate)
        {
            Console.ForegroundColor = ConsoleColor.Yellow;
            Console.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {_prefix} [WARN] {message}");
            Console.ResetColor();
        }
    }

    public void LogError(string message)
    {
        lock (_gate)
        {
            Console.ForegroundColor = ConsoleColor.Red;
            Console.Error.WriteLine($"{DateTime.Now:HH:mm:ss.fff} {_prefix} [ERR ] {message}");
            Console.ResetColor();
        }
    }
}
