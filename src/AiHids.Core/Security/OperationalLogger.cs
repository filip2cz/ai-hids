using System.Text;

namespace AiHids.Core.Security;

public sealed class OperationalLogger
{
    private readonly string _logsDir;
    private readonly Lock _sync = new();

    public OperationalLogger(string logsDir)
    {
        _logsDir = logsDir;
    }

    public void Info(string component, string message) => Write("INFO", component, message);
    public void Warn(string component, string message) => Write("WARN", component, message);
    public void Error(string component, string message) => Write("ERROR", component, message);

    private void Write(string level, string component, string message)
    {
        // Operational logs must never store secrets, command lines, or raw registry values.
        RedactionResult safe = Redactor.RedactCommandText(message, redactUsernames: false);
        string sanitized = (safe.Value ?? string.Empty).Replace("\r", " ").Replace("\n", " ");
        if (sanitized.Length > 1000)
        {
            sanitized = sanitized[..1000] + "...";
        }

        string line = $"{DateTime.UtcNow:yyyy-MM-ddTHH:mm:ss.fffZ} [{level}] [{component}] {sanitized}{Environment.NewLine}";
        string logFile = Path.Combine(_logsDir, $"ai-hids-{DateTime.UtcNow:yyyyMMdd}.log");

        lock (_sync)
        {
            try
            {
                Directory.CreateDirectory(_logsDir);
                File.AppendAllText(logFile, line, new UTF8Encoding(false));
            }
            catch
            {
                // Logging must never crash collector or runner operations.
            }
        }
    }
}
