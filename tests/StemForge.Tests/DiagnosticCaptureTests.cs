using System;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using StemForge.Core.Live.Automation;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// A diagnostic file either proves something or does not exist.
///
/// The run of 2026-11-21 17:14 left a screenshot of 1,845,285 bytes that were all zero, with no PNG
/// header anywhere in it, and the log line that named it was written as though the file had been
/// looked at. Nothing in the product could tell the difference before: the save was never read back,
/// and every way the capture could fail collapsed into one <c>null</c> that the caller skipped.
/// </summary>
public class DiagnosticCaptureTests
{
    [Fact]
    public void ARealCaptureRoundTripsAndVerifies()
    {
        using var workspace = new TempWorkspace();
        using var bitmap = new Bitmap(64, 32);

        var attempt = ScreenCapture.TrySaveVerified(bitmap, workspace.NewFolder("shots"), "a.png", "test");

        Assert.True(attempt.Wrote);
        Assert.Equal(ScreenCapture.CaptureFailure.None, attempt.Failure);
        Assert.NotNull(attempt.Path);
        Assert.True(File.Exists(attempt.Path));
        Assert.True(attempt.Bytes > 8);
        Assert.Equal("test", attempt.Source);
    }

    /// <summary>
    /// The exact shape of the 17:14 witness: the right size, and not one PNG byte at the front.
    /// </summary>
    [Fact]
    public void AFileOfNothingButZeroBytesIsNotAWitness()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("zeroed.png");
        using (var stream = new FileStream(path, FileMode.CreateNew, FileAccess.Write))
        {
            stream.Write(new byte[1_845_285]);
        }

        var (isPng, length, why) = ScreenCapture.ReadBackPng(path);

        Assert.False(isPng);
        Assert.Equal(1_845_285, length);
        Assert.Contains("not a PNG signature", why);
    }

    [Fact]
    public void GarbageOfTheRightSizeIsStillRejected()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("garbage.png");
        File.WriteAllBytes(path, new byte[] { 0, 1, 2, 3, 4, 5, 6, 7, 8, 9, 10, 11, 12, 13, 14, 15 });

        var (isPng, length, why) = ScreenCapture.ReadBackPng(path);

        Assert.False(isPng);
        Assert.Equal(16, length);
        Assert.NotNull(why);
    }

    [Fact]
    public void AFileShorterThanAHeaderIsRejected()
    {
        using var workspace = new TempWorkspace();
        var path = workspace.Path("stub.png");
        File.WriteAllBytes(path, new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G' });

        var (isPng, _, why) = ScreenCapture.ReadBackPng(path);

        Assert.False(isPng);
        Assert.Contains("shorter than a PNG header", why);
    }

    /// <summary>
    /// Guards the absence of a size floor: the smallest honest capture must still pass, or a future
    /// "at least 1 KiB" rule would reject real files for no reason.
    /// </summary>
    [Fact]
    public void ASmallButRealPngPasses()
    {
        using var workspace = new TempWorkspace();
        using var bitmap = new Bitmap(1, 1);
        var path = Path.Combine(workspace.NewFolder("tiny"), "one.png");
        bitmap.Save(path, ImageFormat.Png);

        var (isPng, length, _) = ScreenCapture.ReadBackPng(path);

        Assert.True(isPng);
        Assert.True(length > 8);
    }

    [Fact]
    public void AMissingFileIsSaidSoRatherThanThrown()
    {
        using var workspace = new TempWorkspace();

        var (isPng, length, why) = ScreenCapture.ReadBackPng(workspace.Path("never-written.png"));

        Assert.False(isPng);
        Assert.Equal(0, length);
        Assert.Contains("not there", why);
    }

    /// <summary>
    /// Three ways a window capture fails used to return the same <c>null</c>, which the caller read as
    /// "try the desktop". Now each names itself, and none of them throws.
    /// </summary>
    [Fact]
    public void AWindowWithNoRectangleSaysWhichPartFailed()
    {
        using var workspace = new TempWorkspace();

        var attempt = ScreenCapture.TrySaveWindow(IntPtr.Zero, workspace.NewFolder("shots"), "n.png", "live-window");

        Assert.False(attempt.Wrote);
        Assert.Equal(ScreenCapture.CaptureFailure.RectUnavailable, attempt.Failure);
        Assert.Null(attempt.Path);
    }

    [Fact]
    public void ASaveIntoAPathThatIsAlreadyAFileReportsTheSave()
    {
        using var workspace = new TempWorkspace();
        var blocker = workspace.Path("blocked");
        File.WriteAllText(blocker, "not a folder");
        using var bitmap = new Bitmap(8, 8);

        var attempt = ScreenCapture.TrySaveVerified(bitmap, blocker, "n.png", "test");

        Assert.False(attempt.Wrote);
        Assert.Equal(ScreenCapture.CaptureFailure.SaveThrew, attempt.Failure);
        Assert.False(string.IsNullOrEmpty(attempt.Detail));
    }
}
