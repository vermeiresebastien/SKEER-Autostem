using System.Globalization;

namespace StemForge.Core.Logging;

/// <summary>
/// The one place this product's clocks live.
///
/// Filenames, screenshot names and the startup trace are local time because they are read in
/// Explorer and against the taskbar clock; the log bodies are UTC because lines from two machines
/// have to order themselves. The two differ by hours, and that used to be invisible:
/// run-20261121-171433 wrote its own first line as 16:14:33, so the file and its contents disagreed
/// about when the run started. The header states the offset once, at the top, so a reader never has
/// to work out which clock a timestamp came from.
/// </summary>
public static class LogClock
{
    /// <summary>The stamp shape used inside every file name this app writes.</summary>
    public const string StampFormat = "yyyyMMdd-HHmmss";

    /// <summary>A file-name stamp in local time, e.g. <c>20261121-171433</c>.</summary>
    public static string LocalStamp(DateTime? at = null) =>
        (at ?? DateTime.Now).ToString(StampFormat, CultureInfo.InvariantCulture);

    /// <summary>A readable local timestamp for a line, e.g. <c>2026-11-21 17:14:33.773</c>.</summary>
    public static string LocalTime(DateTime? at = null) =>
        (at ?? DateTime.Now).ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture);

    /// <summary>The desk's offset from UTC, written the way a person writes it: <c>UTC+hh:mm</c>.</summary>
    public static string Offset(DateTime local)
    {
        var delta = TimeZoneInfo.Local.GetUtcOffset(local);
        var sign = delta < TimeSpan.Zero ? "-" : "+";
        var absolute = delta.Duration();
        return $"UTC{sign}{absolute.Hours:00}:{absolute.Minutes:00}";
    }

    /// <summary>
    /// The first line of every run log. Both clocks on one line so a reader never has to convert
    /// between the file name and the timestamps inside it.
    /// </summary>
    public static string Header(DateTime localNow, DateTime utcNow) =>
        $"run log opened at {localNow:yyyy-MM-dd HH:mm:ss} local " +
        $"(= {utcNow:yyyy-MM-dd HH:mm:ss} UTC), {Offset(localNow)}";
}
