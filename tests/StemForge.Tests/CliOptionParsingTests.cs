using System;
using System.Linq;
using StemForge.Cli;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// How the headless companion reads the arguments it was given.
///
/// What these cases have in common is silence: a switch nobody reads, a value attached with `=`,
/// an option's own value, and a duplicated option all used to leave the command line accepting the
/// invocation and doing something else. For a tool that runs overnight and moves the output of a
/// separation, "did the wrong thing and exited 0" is the worst answer it can give, so the rule the
/// accessor already states for a missing value - an argument that cannot be honoured is an error
/// rather than a default - is applied here to the whole argument list.
/// </summary>
public sealed class CliOptionParsingTests
{
    [Fact]
    public void AnOptionWrittenWithAnEqualsIsReadAsThatOption()
    {
        var args = CliArguments.For(new[] { "--dest=D:\\out", "track.wav" });

        // The name is what an option is matched on, so `--dest=X` has to be `--dest` with a value
        // rather than a token that matches nothing and then gets ignored.
        Assert.Equal("D:\\out", args.Value("--dest"));
        Assert.Equal(new[] { "track.wav" }, args.Positionals());
    }

    [Fact]
    public void AnOptionValueIsNeverMistakenForASourceFile()
    {
        var args = CliArguments.For(new[] { "--mode", "speed", "--stems", "drums", "track.wav" });

        Assert.Equal("speed", args.Value("--mode"));
        Assert.Equal("drums", args.Value("--stems"));

        // Only the file is a source. Reading `run --stems drums --dest D:\\out track.wav` used to
        // hand "drums" to the queue as a path, because the value that was excluded belonged to
        // --dest alone.
        Assert.Equal(new[] { "track.wav" }, args.Positionals());
    }

    [Fact]
    public void AFlagIsNotAnOptionAndKeepsItsValueOutOfThePositionals()
    {
        var args = CliArguments.For(new[] { "--simulate", "--dest", "D:\\out", "track.wav" });

        Assert.True(args.Flag("--simulate"));
        Assert.Equal("D:\\out", args.Value("--dest"));
        Assert.Equal(new[] { "track.wav" }, args.Positionals());

        // A flag asked for as if it took a value is still the error it was made into: the token
        // after it belongs to something else or to nothing.
        args = CliArguments.For(new[] { "--simulate", "--close" });
        Assert.Throws<ArgumentException>(() => args.Value("--simulate"));
    }

    [Fact]
    public void ASwitchThatNamesNoOptionIsRefusedBeforeTheCommandStartsWork()
    {
        var args = CliArguments.For(new[] { "--dst", "D:\\out", "track.wav" });
        args.Value("--dest"); // not there; the call the verb makes for the option it does know

        var refusal = Assert.Throws<ArgumentException>(() => args.RejectUnconsumedSwitches("run"));
        Assert.Contains("--dst", refusal.Message, StringComparison.Ordinal);

        // A typo is not a default: `run track.wav --dst D:\\out` separated into the folder the
        // settings remembered while the operator believed they had pointed it somewhere else.
        var unknownValueForm = CliArguments.For(new[] { "--destx=D:\\out", "track.wav" });
        Assert.Throws<ArgumentException>(() => unknownValueForm.RejectUnconsumedSwitches("run"));
    }

    [Fact]
    public void AFlagNobodyReadsIsRefusedTheSameWay()
    {
        var args = CliArguments.For(new[] { "--simluate", "track.wav" });

        var refusal = Assert.Throws<ArgumentException>(() => args.RejectUnconsumedSwitches("run"));
        Assert.Contains("--simluate", refusal.Message, StringComparison.Ordinal);
    }

    [Fact]
    public void OneOptionNamedTwiceWithDifferentValuesIsRefused()
    {
        var args = CliArguments.For(new[] { "--dest", "D:\\one", "--dest", "D:\\two", "track.wav" });

        // Two values for one option cannot both be honoured, and the first index winning is the
        // same silence as an ignored switch. Re-reading one value is not a conflict.
        Assert.Throws<ArgumentException>(() => args.Value("--dest"));

        var once = CliArguments.For(new[] { "--dest", "D:\\one", "track.wav" });
        Assert.Equal("D:\\one", once.Value("--dest"));
        Assert.Equal("D:\\one", once.Value("--dest"));
    }

    [Fact]
    public void ARepeatedOptionWithTheSameValueTwiceIsNotAConflict()
    {
        var args = CliArguments.For(new[] { "--simulate", "--simulate", "track.wav" });

        Assert.True(args.Flag("--simulate"));
        Assert.True(args.Flag("--simulate"));
        Assert.Equal(new[] { "track.wav" }, args.Positionals());
    }

    [Fact]
    public void RunRefusesTheWorkFolderSwitchThatOnlyPrepareReads()
    {
        // The usage text and README both promised `run --work DIR` while nothing in run read it, so
        // the scratch projects went where the settings said and the operator believed they went where
        // they typed. It is refused rather than honoured here: choosing a working folder for a whole
        // batch decides where Live's project and Samples land for every job, and that is not a
        // side effect of a parser change. Where it is booked instead is in the plan's Task 11.4.
        var args = CliArguments.For(new[] { "--work", "D:\\scratch", "--dest", "D:\\out", "track.wav" });

        Assert.Equal("D:\\out", args.Value("--dest"));
        var unread = Assert.Throws<ArgumentException>(() => args.RejectUnconsumedSwitches("run"));

        Assert.Contains("--work", unread.Message);
    }
}
