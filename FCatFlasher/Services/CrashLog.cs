using System.IO;
using System.Text;

namespace FCatFlasher.Services;

/// <summary>
/// Small on-disk log that survives a crash of the process:
///  - crash.log: unhandled .NET exceptions (UI thread, background threads, unobserved tasks);
///  - trace.log: breadcrumbs before/after native CubeProgrammer_API calls. A native crash
///    (AccessViolation in the DLL) kills the process without any .NET handler running,
///    so the last lines of trace.log show which call was in progress.
/// Both files are in %LOCALAPPDATA%\FCatFlasher.
/// </summary>
internal static class CrashLog
{
    private const long MaxTraceBytes = 2 * 1024 * 1024;

    private static readonly object Sync = new();
    private static readonly string Directory_ = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "FCatFlasher");

    public static string CrashPath { get; } = Path.Combine(Directory_, "crash.log");
    public static string TracePath { get; } = Path.Combine(Directory_, "trace.log");

    public static void Exception(string source, Exception? exception)
    {
        Write(CrashPath, $"=== {DateTime.Now:yyyy-MM-dd HH:mm:ss.fff} {source} ==={Environment.NewLine}" +
                         $"{exception}{Environment.NewLine}");
        Trace($"CRASH {source}: {exception?.GetType().Name}: {exception?.Message}");
    }

    public static void Trace(string message)
    {
        Write(TracePath, $"{DateTime.Now:HH:mm:ss.fff} [{Environment.CurrentManagedThreadId}] {message}{Environment.NewLine}");
    }

    private static void Write(string path, string text)
    {
        try
        {
            lock (Sync)
            {
                Directory.CreateDirectory(Directory_);

                var file = new FileInfo(path);
                if (path == TracePath && file.Exists && file.Length > MaxTraceBytes)
                {
                    string old = path + ".old";
                    File.Copy(path, old, overwrite: true);
                    File.Delete(path);
                }

                // Opened and closed on every line: the text reaches the OS before the next native
                // call, so it is kept even if the process dies (no fsync needed for that).
                using var stream = new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                byte[] bytes = Encoding.UTF8.GetBytes(text);
                stream.Write(bytes, 0, bytes.Length);
                stream.Flush();
            }
        }
        catch
        {
            // Logging must never be the reason the application fails.
        }
    }
}
