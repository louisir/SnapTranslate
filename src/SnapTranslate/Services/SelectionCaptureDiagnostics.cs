using System;
using System.IO;

namespace SnapTranslate.Services;

internal static class SelectionCaptureDiagnostics
{
    private const long MaxLogBytes = 512 * 1024;
    private static readonly bool Enabled =
        Environment.GetEnvironmentVariable("SNAPTRANSLATE_SELECTION_DIAGNOSTICS") == "1";
    private static readonly object SyncRoot = new();
    private static bool _initialized;

    public static string LogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "SnapTranslate",
        "selection-diagnostics.log");

    public static void Write(string message)
    {
        if (!Enabled)
        {
            return;
        }

        try
        {
            lock (SyncRoot)
            {
                string? directory = Path.GetDirectoryName(LogPath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                if (!_initialized)
                {
                    File.WriteAllText(
                        LogPath,
                        $"=== SnapTranslate selection diagnostics {DateTimeOffset.Now:O} ==={Environment.NewLine}");
                    _initialized = true;
                }
                else if (File.Exists(LogPath) && new FileInfo(LogPath).Length > MaxLogBytes)
                {
                    File.WriteAllText(LogPath, string.Empty);
                }

                File.AppendAllText(
                    LogPath,
                    $"{DateTimeOffset.Now:O} {message}{Environment.NewLine}");
            }
        }
        catch
        {
        }
    }

    public static string Text(string? value)
    {
        return value is null ? "<null>" : $"<length={value.Length}>";
    }
}
