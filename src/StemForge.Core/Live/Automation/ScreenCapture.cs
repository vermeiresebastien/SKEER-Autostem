using System.Drawing;
using System.Drawing.Imaging;

namespace StemForge.Core.Live.Automation;

/// <summary>
/// Captures the screen so the runner can verify visually where it is and leave
/// evidence behind when something unexpected happens. Captures are saved into the log
/// folder and referenced from the run log.
/// </summary>
public static class ScreenCapture
{
    public static Bitmap CaptureRegion(int x, int y, int width, int height)
    {
        var bitmap = new Bitmap(Math.Max(1, width), Math.Max(1, height), PixelFormat.Format32bppArgb);
        using var graphics = Graphics.FromImage(bitmap);
        graphics.CopyFromScreen(x, y, 0, 0, bitmap.Size, CopyPixelOperation.SourceCopy);
        return bitmap;
    }

    public static Bitmap CaptureWindow(WindowRect rect) =>
        CaptureRegion(rect.X, rect.Y, rect.Width, rect.Height);

    /// <summary>Captures the whole virtual desktop (used when diagnosing focus problems).</summary>
    public static Bitmap CaptureDesktop()
    {
        var left = 0; var top = 0; var right = 0; var bottom = 0;
        foreach (var screen in System.Windows.Forms.Screen.AllScreens)
        {
            left = Math.Min(left, screen.Bounds.Left);
            top = Math.Min(top, screen.Bounds.Top);
            right = Math.Max(right, screen.Bounds.Right);
            bottom = Math.Max(bottom, screen.Bounds.Bottom);
        }
        return CaptureRegion(left, top, right - left, bottom - top);
    }

    public static string Save(Bitmap bitmap, string folder, string name)
    {
        Directory.CreateDirectory(folder);
        var path = Path.Combine(folder, name);
        bitmap.Save(path, ImageFormat.Png);
        return path;
    }

    /// <summary>Why a diagnostic capture did not leave a readable file.</summary>
    public enum CaptureFailure { None, RectUnavailable, CaptureThrew, SaveThrew, ContentUnverified }

    /// <summary>
    /// What one capture attempt produced. The signature check exists because a run on 2026-11-21
    /// left a 1,845,285-byte "diagnostic screenshot" that was entirely zero bytes and no log line
    /// said so: GDI+ and StreamWriter do not promise a complete write, and a witness nobody can
    /// open is worse than no witness, because it gets cited as if it could be.
    /// </summary>
    public sealed record CaptureAttempt(
        string? Path,
        long Bytes,
        CaptureFailure Failure,
        string Source,
        string? Detail = null)
    {
        public bool Wrote => Failure == CaptureFailure.None && Path is not null;
    }

    private static ReadOnlySpan<byte> PngSignature =>
        new byte[] { 0x89, (byte)'P', (byte)'N', (byte)'G', 0x0D, 0x0A, 0x1A, 0x0A };

    /// <summary>
    /// Saves and then reads back the first eight bytes. A file that is not a PNG is deleted: a
    /// half-written witness is only evidence of the thing that failed to write it.
    /// </summary>
    public static CaptureAttempt TrySaveVerified(Bitmap bitmap, string folder, string name, string source)
    {
        string path;
        try
        {
            path = Save(bitmap, folder, name);
        }
        catch (Exception ex)
        {
            return new CaptureAttempt(null, 0, CaptureFailure.SaveThrew, source, ex.Message);
        }

        long length;
        bool isPng;
        string? why;
        (isPng, length, why) = ReadBackPng(path);
        return isPng
            ? new CaptureAttempt(path, length, CaptureFailure.None, source)
            : RemoveUnverified(path, length, source, why ?? "the bytes written were not a PNG");
    }

    /// <summary>
    /// Opens the file again and looks at what is actually there. Split out so a forged witness can
    /// be tested without needing a desktop that fails to draw.
    /// </summary>
    public static (bool IsPng, long Length, string? Why) ReadBackPng(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return (false, 0, "the file is not there");
            var length = info.Length;
            if (length <= PngSignature.Length)
                return (false, length, "the file is shorter than a PNG header");

            using var stream = File.OpenRead(path);
            var header = new byte[PngSignature.Length];
            if (stream.Read(header, 0, header.Length) != header.Length)
                return (false, length, "the header could not be read back");

            return header.SequenceEqual(PngSignature)
                ? (true, length, null)
                : (false, length, "the first bytes are not a PNG signature");
        }
        catch (Exception ex)
        {
            return (false, 0, ex.Message);
        }
    }

    private static CaptureAttempt RemoveUnverified(string path, long length, string source, string why)
    {
        try { File.Delete(path); } catch { /* the file may be held by whatever else died */ }
        return new CaptureAttempt(null, length, CaptureFailure.ContentUnverified, source, why);
    }

    /// <summary>
    /// Captures and saves a window, and says which of its three ways of failing it failed by.
    /// </summary>
    public static CaptureAttempt TrySaveWindow(IntPtr hWnd, string folder, string name, string source)
    {
        WindowRect? rect;
        try
        {
            rect = WindowControl.GetRect(hWnd);
        }
        catch (Exception ex)
        {
            return new CaptureAttempt(null, 0, CaptureFailure.RectUnavailable, source, ex.Message);
        }

        if (rect is null)
            return new CaptureAttempt(null, 0, CaptureFailure.RectUnavailable, source, "the window has no rectangle");

        Bitmap bitmap;
        try
        {
            bitmap = CaptureWindow(rect);
        }
        catch (Exception ex)
        {
            return new CaptureAttempt(null, 0, CaptureFailure.CaptureThrew, source, ex.Message);
        }

        using (bitmap)
        {
            return TrySaveVerified(bitmap, folder, name, source);
        }
    }
}
