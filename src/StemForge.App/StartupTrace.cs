using System.IO;
using StemForge.Core.Logging;

namespace StemForge.App;

/// <summary>
/// Minimal startup trace. A desktop app that fails before its window appears leaves no
/// console output, so the first few steps are recorded to a file next to the app's data.
/// Stamps are local, the same convention as every file name this app writes; a run log's
/// body lines are UTC and name their offset on their first line.
/// </summary>
internal static class StartupTrace
{
    private static readonly object Gate = new();

    public static string FilePath { get; } =
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SkeerAutoSTEM",
            "startup.log");

    public static void Write(string message)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(FilePath)!);
                File.AppendAllText(FilePath, $"{LogClock.LocalTime()} {message}{Environment.NewLine}");
            }
        }
        catch
        {
            // Tracing must never be the reason the app fails.
        }
    }
}
