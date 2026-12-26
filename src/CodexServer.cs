using Microsoft.Win32;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;

namespace CodexHistory;

public enum HistoryAction { Index, Archive, Unarchive, Delete }

// A single local app-server handles one batch, with at most one request in flight.
internal sealed class CodexServer : IAsyncDisposable
{
    private readonly Process process;
    private int sequence;
    private readonly string root;

    private static string LocateCodex()
    {
        const string key = @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages";
        using var packages = Registry.CurrentUser.OpenSubKey(key);
        if (packages != null)
        {
            foreach (var name in packages.GetSubKeyNames().Where(n => n.StartsWith("OpenAI.Codex_") &&
                         n.EndsWith("__2p2nqsd0c76g0")).OrderDescending())
            {
                using var package = packages.OpenSubKey(name);
                if (package?.GetValue("PackageRootFolder") is not string directory) continue;
                var path = Path.Combine(directory, "app", "resources", "codex.exe");
                if (File.Exists(path)) return path;
            }
        }
        string npm = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            @"npm\node_modules\@openai\codex\node_modules\@openai\codex-win32-x64\vendor\x86_64-pc-windows-msvc\bin\codex.exe");
        if (File.Exists(npm)) return npm;
        throw new FileNotFoundException("找不到 Codex 本地服务，请检查桌面版安装。");
    }

    public CodexServer(string home)
    {
        root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(home));
        var start = new ProcessStartInfo(LocateCodex())
        {
            WorkingDirectory = root,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardInputEncoding = new UTF8Encoding(false),
            StandardOutputEncoding = Encoding.UTF8
        };
        start.ArgumentList.Add("app-server");
        start.ArgumentList.Add("--stdio");
        start.Environment["CODEX_HOME"] = root;
        start.Environment.Remove("CODEX_THREAD_ID");
        if (!string.Equals(root, Path.TrimEndingDirectorySeparator(Path.GetFullPath(HistoryStore.Home)), StringComparison.OrdinalIgnoreCase))
        {
            start.Environment["CODEX_SQLITE_HOME"] = root;
            start.Environment.Remove("OPENAI_API_KEY");
            start.Environment.Remove("CODEX_API_KEY");
        }
        process = Process.Start(start) ?? throw new IOException("无法启动 Codex 本地服务。");
        process.BeginErrorReadLine();
    }

    public async Task InitializeAsync()
    {
        var response = await RequestAsync("initialize", new
        {
            clientInfo = new { name = "codex_history", title = "Codex 本地历史", version = "1.0.0" }
        });
        string home = response.StringValue("codexHome");
        if (string.IsNullOrEmpty(home) || !string.Equals(Path.TrimEndingDirectorySeparator(Path.GetFullPath(home)),
            root, StringComparison.OrdinalIgnoreCase))
            throw new InvalidDataException("Codex 数据目录与当前历史目录不一致，已停止处理。");
        await WriteAsync(new { method = "initialized", @params = new { } });
    }

    public static async Task<(string Default, HashSet<string> Names)> ProvidersAsync(string home)
    {
        await using var server = new CodexServer(home);
        await server.InitializeAsync();
        var config = (await server.RequestAsync("config/read", new { })).GetProperty("config");
        var field = config.GetProperty("model_provider");
        string provider = field.GetString() ?? "openai";
        if (string.IsNullOrWhiteSpace(provider) || provider.Any(char.IsControl))
            throw new InvalidDataException("无法确定默认提供商。");
        var names = new HashSet<string>(StringComparer.Ordinal) { "openai", provider };
        if (config.TryGetProperty("model_providers", out var providers) && providers.ValueKind == JsonValueKind.Object)
            foreach (var item in providers.EnumerateObject()) names.Add(item.Name);
        return (provider, names);
    }

    public async Task RunAsync(Guid id, HistoryAction action)
    {
        // A metadata read lets Codex repair its own index without opening a conversation or starting a turn.
        string threadId = id.ToString();
        switch (action)
        {
            case HistoryAction.Index:
                var result = await RequestAsync("thread/read", new { threadId, includeTurns = false });
                if (!result.TryGetProperty("thread", out var thread) || !Guid.TryParse(thread.StringValue("id"), out var actual) || actual != id)
                    throw new InvalidDataException("返回的会话编号不匹配。");
                break;
            case HistoryAction.Archive:
                await RequestAsync("thread/archive", new { threadId });
                break;
            case HistoryAction.Unarchive:
                await RequestAsync("thread/unarchive", new { threadId });
                break;
            case HistoryAction.Delete:
                await RequestAsync("thread/delete", new { threadId });
                break;
            default:
                throw new ArgumentOutOfRangeException(nameof(action));
        }
    }

    private async Task WriteAsync(object message)
    {
        await process.StandardInput.WriteLineAsync(JsonSerializer.Serialize(message));
        await process.StandardInput.FlushAsync();
    }

    private async Task<JsonElement> RequestAsync(string method, object parameters)
    {
        int id = ++sequence;
        await WriteAsync(new { id, method, @params = parameters });
        using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(3));
        while (true)
        {
            string? line;
            try { line = await process.StandardOutput.ReadLineAsync(deadline.Token); }
            catch (OperationCanceledException) { throw new TimeoutException("Codex 响应超时，请刷新后检查。"); }
            if (line == null) throw new IOException("Codex 本地服务已退出。");
            using var packet = JsonDocument.Parse(line);
            var data = packet.RootElement;
            if (!data.TryGetProperty("id", out var number)) continue;
            if (data.TryGetProperty("method", out _))
            {
                await WriteAsync(new { id = number, error = new { code = -32601, message = "Unsupported request" } });
                continue;
            }
            if (number.ValueKind != JsonValueKind.Number || !number.TryGetInt32(out int reply) || reply != id) continue;
            if (data.TryGetProperty("error", out var error))
            {
                var reason = error.StringValue("message");
                if (method == "thread/delete" && error.TryGetProperty("code", out var code) &&
                    code.ValueKind == JsonValueKind.Number && code.TryGetInt32(out var numberCode) && numberCode == -32601)
                    reason = "当前 Codex 版本不支持永久删除，请更新桌面版后重试。";
                else if (reason.Contains("writer", StringComparison.OrdinalIgnoreCase) ||
                    reason.Contains("locked", StringComparison.OrdinalIgnoreCase))
                    reason = "会话正在被使用，请等任务结束或关闭占用它的窗口后重试。";
                throw new CodexRequestException(reason.Length > 0 ? reason : "Codex 未接受本次操作。");
            }
            return data.GetProperty("result").Clone();
        }
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            process.StandardInput.Close();
            using var end = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            await process.WaitForExitAsync(end.Token);
        }
        catch (OperationCanceledException) { /* Closed stdin allows the server to finish its pending file operation. */ }
        catch (IOException) { }
        finally { process.Dispose(); }
    }
}

internal sealed class CodexRequestException(string reason) : Exception(reason);
