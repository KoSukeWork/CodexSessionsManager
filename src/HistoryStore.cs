using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexHistory;

public enum ChatSection { Active, Archived, Agents, Unindexed, IndexOnly }

internal sealed record IndexLocation(string File, bool Desktop, string Key, string RolloutPath);

public sealed record IndexInfo(string Sources, string Excerpt, string RecordedPath, bool ChatGpt)
{
    // A null list denotes a protected source, including the current state database.
    internal IndexLocation[]? CleanupLocations { get; init; }
}

public sealed record Chat(Guid Id, string? File, string Title, string Directory, string Provider,
                        DateTime Updated, bool Archived, bool IsAgent, bool Indexed, ProjectFolder Project,
                        IndexInfo? Info = null)
{
    public ChatSection Section => this switch
    {
        { File: null } => ChatSection.IndexOnly,
        { Indexed: false } => ChatSection.Unindexed,
        { IsAgent: true } => ChatSection.Agents,
        { Archived: true } => ChatSection.Archived,
        _ => ChatSection.Active
    };

    public string LocalLink => $"codex://threads/{Id:D}";
    public bool CanCleanIndex => File == null && !Indexed && Info?.CleanupLocations is { Length: > 0 };
    public string UpdatedLabel => Updated == DateTime.MinValue ? "时间未知" : $"{Updated:yyyy-MM-dd HH:mm}";
    public string ArchiveLabel => Archived ? "已归档" : "";
    public string Folder => Path.GetFileName(Directory.TrimEnd('\\', '/')) is { Length: > 0 } name
        ? name : "本地会话";
    public string DateLabel
    {
        get
        {
            if (Updated == DateTime.MinValue) return "时间未知";
            string date = Updated.Date == DateTime.Today ? Updated.ToString("HH:mm") :
                Updated.Year == DateTime.Now.Year ? Updated.ToString("MM/dd") : Updated.ToString("yyyy/MM/dd");
            return Archived && Section != ChatSection.Archived ? $"已归档 · {date}" : date;
        }
    }
    public bool Matches(string query) => Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Project.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Directory.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Provider.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Info?.Sources.Contains(query, StringComparison.OrdinalIgnoreCase) == true
        || Info?.Excerpt.Contains(query, StringComparison.OrdinalIgnoreCase) == true;
}

public sealed record Inventory(List<Chat> Chats, string Notice, bool IndexReadFailed = false);

public static partial class HistoryStore
{
    public static string Home => Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } root
        ? root : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    private static readonly FileShare Shared = FileShare.ReadWrite | FileShare.Delete;
    private static readonly Regex WhiteSpace = new(@"\s+", RegexOptions.Compiled);
    private static string CleanTitle(string text)
    {
        string shortText = text.Length > 300 ? text[..300] + "…" : text;
        return WhiteSpace.Replace(shortText, " ").Trim();
    }

    internal static string CleanDirectory(string path) =>
        path.StartsWith(@"\\?\UNC\") ? @"\\" + path[8..] :
        path.StartsWith(@"\\?\") ? path[4..] : path;

    private static Dictionary<Guid, string> LoadNames(string root, List<string> notices)
    {
        var result = new Dictionary<Guid, string>();
        string path = Path.Combine(root, "session_index.jsonl");
        if (!File.Exists(path)) return result;
        try
        {
            using var stream = File.Open(path, FileMode.Open, FileAccess.Read, Shared);
            using var reader = new StreamReader(stream);
            while (reader.ReadLine() is { } line)
            {
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var entry = doc.RootElement;
                    var name = entry.StringValue("thread_name");
                    if (name.Length > 0 && Guid.TryParse(entry.StringValue("id"), out var id)) result[id] = name;
                }
                catch (JsonException) { } // The last entry can still be in the process of being written.
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notices.Add("部分会话名称暂时不可用");
        }
        return result;
    }

    public static Inventory Scan(string root)
    {
        if (!Directory.Exists(root)) return new([], "找不到本机 Codex 数据目录");
        var notices = new List<string>();
        var catalog = new ProjectCatalog();
        var index = ReadIndexes(root, catalog, notices, out bool mainFailed);
        try { catalog.LoadDesktopAssignments(root); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            notices.Add("旧版项目归属暂时不可用");
        }
        var names = LoadNames(root, notices);
        var chats = new Dictionary<Guid, Chat>();
        int unreadable = 0;
        foreach (var folder in new[] { "sessions", "archived_sessions" })
        {
            var dir = new DirectoryInfo(Path.Combine(root, folder));
            if (!dir.Exists) continue;
            var options = new EnumerationOptions
            {
                RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint
            };
            foreach (var file in dir.EnumerateFiles("*.jsonl*", options))
            {
                var name = file.Name;
                if (name.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)) name = name[..^4];
                if (!name.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) || name.Length < 42 ||
                    !Guid.TryParseExact(name[^42..^6], "D", out Guid id)) continue;
                if (chats.TryGetValue(id, out var existing) && existing.File?.EndsWith(".zst") != true) continue;
                var metadata = index.GetValueOrDefault(id);
                var primary = metadata?.InMainIndex == true ? metadata : null;
                string title = names.GetValueOrDefault(id) ?? primary?.Title ?? "";
                bool archived = primary?.Archived ?? folder == "archived_sessions";
                DateTime time = primary?.Updated ?? DateTime.MinValue;
                string cwd = primary?.Directory ?? "";
                string provider = primary?.Provider ?? "";
                bool agent = primary?.IsAgent ?? false;
                if (primary == null || string.IsNullOrWhiteSpace(title) && !agent)
                {
                    try
                    {
                        var head = Transcript.ReadHeader(file.FullName, string.IsNullOrWhiteSpace(title));
                        if (primary == null)
                        {
                            cwd = head.Directory;
                            provider = head.Provider;
                            agent = head.IsAgent;
                            time = head.Started;
                        }
                        if (string.IsNullOrWhiteSpace(title)) title = head.FirstMessage;
                    }
                    catch (Exception ex) when (Transcript.IsFileError(ex)) { unreadable++; }
                }
                if (metadata != null)
                {
                    title = Prefer(title, metadata.Title);
                    cwd = Prefer(cwd, metadata.Directory);
                    provider = Prefer(provider, metadata.Provider);
                    if (time == DateTime.MinValue) time = metadata.Updated;
                }
                if (time == DateTime.MinValue) time = file.LastWriteTime;
                if (string.IsNullOrWhiteSpace(title)) title = (agent ? "子任务" : "本地会话") + $" · {time:yyyy-MM-dd HH:mm}";
                cwd = CleanDirectory(cwd);
                chats[id] = new Chat(id, file.FullName, CleanTitle(title), cwd, provider,
                                     time, archived, agent, primary != null, catalog.Resolve(id, metadata?.ProjectId, cwd));
            }
        }
        if (unreadable > 0) notices.Add($"{unreadable} 份记录的标题暂时不可读");
        // Match by ID, not rollout_path. Compression can leave an old .jsonl path in SQLite.
        var chatGpt = new ProjectFolder("chatgpt-catalog", "ChatGPT", int.MaxValue - 1);
        foreach (var (id, meta) in index)
        {
            if (chats.ContainsKey(id)) continue;
            string cwd = CleanDirectory(meta.Directory);
            var project = meta.Info.ChatGpt && cwd.Length == 0 ? chatGpt : catalog.Resolve(id, meta.ProjectId, cwd);
            var title = Prefer(names.GetValueOrDefault(id) ?? "", meta.Title);
            if (string.IsNullOrWhiteSpace(title)) title = Prefer(meta.Info.Excerpt, $"未命名记录 · {id.ToString()[..8]}");
            chats[id] = new Chat(id, null, CleanTitle(title), cwd, meta.Provider, meta.Updated,
                meta.Archived, meta.IsAgent, meta.InMainIndex, project, meta.Info);
        }
        ProjectCatalog.DistinguishNames(chats.Values);
        return new(chats.Values.OrderByDescending(c => c.Updated).ToList(), string.Join(" · ", notices), mainFailed);
    }
}
