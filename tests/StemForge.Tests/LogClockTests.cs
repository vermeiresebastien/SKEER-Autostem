using System;
using System.IO;
using System.Text.RegularExpressions;
using StemForge.Core.Logging;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// The two clocks, stated once.
///
/// A run log's name is local and its body is UTC, and on 2026-11-21 that cost real time: the file
/// named 171433 opened itself at 16:14:33. Neither convention is wrong - names are read in Explorer,
/// bodies have to order themselves across machines - but the relationship between them was only in
/// the source. These tests hold the header line that now carries it.
/// </summary>
public class LogClockTests
{
    [Fact]
    public void TheFileStampIsTheShapeEveryFileNameUses()
    {
        var stamp = LogClock.LocalStamp(new DateTime(2026, 11, 21, 17, 14, 33));

        Assert.Equal("20261121-171433", stamp);
        Assert.Equal(15, stamp.Length);
    }

    [Fact]
    public void TheReadableStampKeepsItsMilliseconds()
    {
        Assert.Equal(
            "2026-11-21 17:14:33.773",
            LogClock.LocalTime(new DateTime(2026, 11, 21, 17, 14, 33, 773)));
    }

    /// <summary>
    /// Asserted against this machine's own offset rather than a hardcoded one, because the value that
    /// matters is that the shape is the one a person writes.
    /// </summary>
    [Fact]
    public void TheOffsetIsWrittenTheWayAPersonWritesIt()
    {
        var now = DateTime.Now;

        Assert.Matches(@"^UTC[+-]\d\d:\d\d$", LogClock.Offset(now));
        Assert.Equal(
            $"UTC{(TimeZoneInfo.Local.GetUtcOffset(now) < TimeSpan.Zero ? "-" : "+")}" +
            $"{TimeZoneInfo.Local.GetUtcOffset(now).Duration():hh\\:mm}",
            LogClock.Offset(now));
    }

    [Fact]
    public void TheHeaderNamesBothClocksAndTheirRelationship()
    {
        var local = new DateTime(2026, 11, 21, 17, 14, 33);
        var utc = new DateTime(2026, 11, 21, 16, 14, 33);

        var line = LogClock.Header(local, utc);

        Assert.Contains("run log opened at 2026-11-21 17:14:33 local", line);
        Assert.Contains("(= 2026-11-21 16:14:33 UTC)", line);
        Assert.NotNull(Regex.Match(line, @"UTC[+-]\d\d:\d\d").Value);
    }

    [Fact]
    public void TheFirstLineOfEveryRunLogIsThatHeader()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("run.log");

        using (var log = new RunLog(path))
        {
            log.Info("something happened");
        }

        var first = File.ReadAllLines(path)[0];

        Assert.Contains("run log opened at", first);
        Assert.Contains("UTC", first);
    }

    /// <summary>
    /// The header is not allowed to disagree with itself: both halves are taken from one instant, so
    /// the gap between them is exactly this desk's offset. Asserting the offset rather than "under an
    /// hour" matters - a machine at UTC+07:00 has an eight-hour gap in a correct header.
    /// </summary>
    [Fact]
    public void TheTwoHalvesOfTheHeaderComeFromOneInstant()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("run.log");
        using (new RunLog(path)) { }

        var header = File.ReadAllLines(path)[0];
        var local = DateTime.ParseExact(
            Regex.Match(header, @"run log opened at (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d)").Groups[1].Value,
            "yyyy-MM-dd HH:mm:ss", null);
        var utc = DateTime.ParseExact(
            Regex.Match(header, @"= (\d{4}-\d\d-\d\d \d\d:\d\d:\d\d) UTC").Groups[1].Value,
            "yyyy-MM-dd HH:mm:ss", null);

        Assert.True(
            local - utc == TimeZoneInfo.Local.GetUtcOffset(utc),
            $"local {local:O} vs utc {utc:O} means the header was built from two separate clock reads");
    }
}
