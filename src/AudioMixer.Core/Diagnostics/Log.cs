using System.Text;

namespace AudioMixer.Core.Diagnostics;

/// <summary>
/// A small file log in <c>%LOCALAPPDATA%\AudioMixer\logs</c>. It never throws: logging must not be the thing that breaks
/// the app. The file rolls over at <see cref="MaxBytes"/>, keeping one older copy.
/// </summary>
public static class Log
{
    const long MaxBytes = 1024 * 1024;
    static readonly Lock Gate = new();
    static readonly TimeSpan RepeatInterval = TimeSpan.FromMinutes(1);
    static string? _lastMessage;
    static DateTime _lastWritten;

    public static string Folder { get; private set; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioMixer", "logs");

    /// <summary>The log file's name without extension (the CLI keeps its own file).</summary>
    public static string Name { get; set; } = "audiomixer";

    public static string FilePath => Path.Combine(Folder, Name + ".log");

    /// <summary>Off in the elevated modes (see App.OnStartup), which must never write into the user's folders.</summary>
    public static bool Enabled { get; set; } = true;

    /// <summary>Points the log somewhere else (tests).</summary>
    public static void UseFolder(string folder) => Folder = folder;

    public static void Info(string message) => Write("INFO", message, null);

    public static void Warn(string message, Exception? error = null) => Write("WARN", message, error);

    public static void Error(string message, Exception? error = null) => Write("ERROR", message, error);

    static void Write(string level, string message, Exception? error)
    {
        if (!Enabled)
            return;
        // Something failing every second (the screen while the base station is unplugged) is written once a minute.
        lock (Gate)
        {
            var now = DateTime.UtcNow;
            if (message == _lastMessage && now - _lastWritten < RepeatInterval)
                return;
            _lastMessage = message;
            _lastWritten = now;
        }
        var line = new StringBuilder()
            .Append(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"))
            .Append(' ').Append(level).Append(' ')
            .Append('[').Append(Environment.CurrentManagedThreadId).Append("] ")
            .Append(message);
        if (error is not null)
            line.Append(Environment.NewLine).Append("    ").Append(error.ToString().ReplaceLineEndings(Environment.NewLine + "    "));
        line.Append(Environment.NewLine);

        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Folder);
                var path = FilePath;
                if (File.Exists(path) && new FileInfo(path).Length > MaxBytes)
                    File.Move(path, Path.Combine(Folder, Name + ".1.log"), overwrite: true);
                File.AppendAllText(path, line.ToString());
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // Nowhere to write it; carry on.
        }
    }
}
