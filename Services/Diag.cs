using System.IO;

namespace ZJie.Services;

public static class Diag
{
    public static bool Enabled { get; } = Environment.GetEnvironmentVariable("ZJIE_DEBUG") == "1" || Environment.GetCommandLineArgs().Contains("--debug");
    public static string LogPath { get; } = Path.Combine(Path.GetTempPath(), "ZJie_debug.log");

    public static void Log(string message)
    {
        if (!Enabled) return;
        try
        {
            File.AppendAllText(LogPath, $"[{DateTime.Now:HH:mm:ss.fff}] {message}{Environment.NewLine}");
        }
        catch
        {
        }
    }
}
