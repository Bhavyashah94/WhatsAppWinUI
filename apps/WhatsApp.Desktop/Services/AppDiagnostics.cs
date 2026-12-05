using System.Diagnostics;
using System.IO;
using System.Reflection;

namespace WhatsApp.Desktop.Services;

/// <summary>
/// Centralized boot and unhandled-exception diagnostic logging for WhatsApp.Desktop.
/// </summary>
public static class AppDiagnostics
{
    private static readonly object LogLock = new();

    public static string GetAppVersion()
    {
        Version? version = typeof(AppDiagnostics).Assembly.GetName().Version;
        return version?.ToString() ?? "1.0.0.0";
    }

    public static string FormatBootstrapMessage(string? version = null)
    {
        return $"[app] bootstrap done version={version ?? GetAppVersion()}";
    }

    public static string FormatExceptionMessage(string source, Exception? exception, string? detail = null, bool? isTerminating = null)
    {
        string typeName = exception?.GetType().Name ?? "UnknownException";
        string message = exception?.Message ?? detail ?? "(no message)";
        string terminatingPart = isTerminating.HasValue ? $" terminating={isTerminating.Value}" : string.Empty;
        string stackPart = string.IsNullOrWhiteSpace(exception?.StackTrace)
            ? string.Empty
            : $"{Environment.NewLine}{exception.StackTrace}";
        return $"[error:{source}] {typeName}: {message}{terminatingPart}{stackPart}";
    }

    public static void WriteLine(string message, string? logPath = null)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        string targetPath = logPath ?? DesktopStoragePaths.SyncDiagnosticLogPath;
        string stamp = DateTimeOffset.UtcNow.ToString("O");
        string entry = $"[{stamp}] {message}{Environment.NewLine}";
        Debug.WriteLine(entry.TrimEnd());

        try
        {
            lock (LogLock)
            {
                string? dir = Path.GetDirectoryName(targetPath);
                if (!string.IsNullOrEmpty(dir))
                {
                    Directory.CreateDirectory(dir);
                }

                File.AppendAllText(targetPath, entry);
            }
        }
        catch
        {
            // Diagnostic logging must never throw during startup or crash handling.
        }
    }
}
