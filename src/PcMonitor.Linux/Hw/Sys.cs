using System.Globalization;

namespace PcMonitor.Linux.Hw;

/// <summary>Small readers for /sys and /proc; a file that is missing or unreadable is just null.</summary>
static class Sys
{
    public static string? Text(string path) { try { return File.ReadAllText(path).Trim(); } catch { return null; } }

    public static double? Number(string path, double scale = 1) =>
        double.TryParse(Text(path), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) ? v / scale : null;

    // One plain write: the kernel takes each write call as a whole value. FileMode.Open, since sysfs files cannot be created.
    public static void Write(string path, int value) => Write(path, value.ToString(CultureInfo.InvariantCulture));

    public static void Write(string path, string value)
    {
        using var f = new FileStream(path, FileMode.Open, FileAccess.Write, FileShare.ReadWrite, 0);
        if (!path.StartsWith("/sys/")) f.SetLength(0); // plain files in tests
        f.Write(System.Text.Encoding.ASCII.GetBytes(value));
    }
}
