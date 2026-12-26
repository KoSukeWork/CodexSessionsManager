using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace CodexHistory;

internal enum DesktopState { Unknown, Stopped, Running, RestartRequired }

internal sealed class DesktopMonitor
{
    private readonly string marker;
    private readonly int session;
    private long repaired;
    public bool HasRepair => repaired > 0;

    public DesktopMonitor(string root, string settings)
    {
        using var current = Process.GetCurrentProcess();
        session = current.SessionId;
        var key = SHA256.HashData(Encoding.UTF8.GetBytes(Path.GetFullPath(root).ToUpperInvariant()));
        marker = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(settings))!,
            $"last-repair-{Convert.ToHexString(key.AsSpan(0, 12))}.txt");
    }

    public void RecordRepair()
    {
        repaired = DateTime.UtcNow.Ticks;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
            File.WriteAllText(marker, repaired.ToString(System.Globalization.CultureInfo.InvariantCulture));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }

    internal static bool IsDesktop(string path)
    {
        var directory = Path.GetDirectoryName(path);
        if (directory == null || Path.GetFileName(directory).Equals("resources", StringComparison.OrdinalIgnoreCase))
            return false;
        var name = Path.GetFileName(path);
        if (!name.Equals("ChatGPT.exe", StringComparison.OrdinalIgnoreCase) &&
            !name.Equals("Codex.exe", StringComparison.OrdinalIgnoreCase)) return false;
        var package = Path.GetFileName(Path.GetDirectoryName(directory));
        return (Path.GetFileName(directory).Equals("app", StringComparison.OrdinalIgnoreCase) &&
                package?.StartsWith("OpenAI.Codex_", StringComparison.OrdinalIgnoreCase) == true)
            || File.Exists(Path.Combine(directory, "resources", "codex.exe"));
    }

    public DesktopState Check()
    {
        try
        {
            if (File.Exists(marker) && long.TryParse(File.ReadAllText(marker), out long ticks))
                repaired = Math.Max(repaired, ticks);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }

        // Electron may replace renderer processes while the desktop remains open.
        long oldest = long.MaxValue;
        bool unknown = false;
        foreach (string name in new[] { "ChatGPT", "Codex" })
        {
            Process[] processes;
            try { processes = Process.GetProcessesByName(name); }
            catch (Exception ex) when (ex is Win32Exception or InvalidOperationException)
            {
                unknown = true;
                continue;
            }
            foreach (var process in processes)
            {
                using (process)
                {
                    try
                    {
                        if (process.SessionId != session) continue;
                        if (process.MainModule?.FileName is not string path) { unknown = true; continue; }
                        if (IsDesktop(path)) oldest = Math.Min(oldest, process.StartTime.ToUniversalTime().Ticks);
                    }
                    catch (InvalidOperationException) { /* Process exited during enumeration. */ }
                    catch (Exception ex) when (ex is Win32Exception or NotSupportedException) { unknown = true; }
                }
            }
        }
        return Classify(oldest, repaired, unknown);
    }

    internal static DesktopState Classify(long oldest, long repaired, bool unknown) =>
        oldest < repaired ? DesktopState.RestartRequired :
        unknown ? DesktopState.Unknown :
        oldest == long.MaxValue ? DesktopState.Stopped : DesktopState.Running;
}
