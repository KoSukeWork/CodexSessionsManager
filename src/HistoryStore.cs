using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexHistory;

public enum ChatSection { Active, Archived, Agents, Unindexed }

public sealed record Chat(Guid Id, string File, string Title, string Directory, string Provider,
                        DateTime Updated, bool Archived, bool IsAgent, bool Indexed, ProjectFolder Project)
{
    public ChatSection Section => this switch
    {
        { Indexed: false } => ChatSection.Unindexed,
        { IsAgent: true } => ChatSection.Agents,
        { Archived: true } => ChatSection.Archived,
        _ => ChatSection.Active
    };

    public string LocalLink => $"codex://threads/{Id:D}";
    public string ArchiveLabel => Archived ? "已归档" : "";
    public string Folder => Path.GetFileName(Directory.TrimEnd('\\', '/')) is { Length: > 0 } name
        ? name : "本地会话";
    public string DateLabel
    {
        get
        {
            string date = Updated.Date == DateTime.Today ? Updated.ToString("HH:mm") :
                Updated.Year == DateTime.Now.Year ? Updated.ToString("MM/dd") : Updated.ToString("yyyy/MM/dd");
            return Archived && Section != ChatSection.Archived ? $"已归档 · {date}" : date;
        }
    }
    public bool Matches(string query) => Title.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Project.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Directory.Contains(query, StringComparison.OrdinalIgnoreCase)
        || Provider.Contains(query, StringComparison.OrdinalIgnoreCase);
}

public sealed record Inventory(List<Chat> Chats, string Notice, bool IndexReadFailed = false);

public static class HistoryStore
{
    private sealed record Metadata(string Title, string Directory, string Provider, DateTime Updated,
                                   bool Archived, bool IsAgent, string ProjectId);

    public static string Home => Environment.GetEnvironmentVariable("CODEX_HOME") is { Length: > 0 } root
        ? root : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".codex");

    private static readonly FileShare Shared = FileShare.ReadWrite | FileShare.Delete;
    private static readonly Regex WhiteSpace = new(@"\s+", RegexOptions.Compiled);
    private static string CleanTitle(string text)
    {
        string shortText = text.Length > 300 ? text[..300] + "…" : text;
        return WhiteSpace.Replace(shortText, " ").Trim();
    }

    private static Dictionary<Guid, Metadata>? LoadIndex(string root, ProjectCatalog catalog, List<string> notices)
    {
        var result = new Dictionary<Guid, Metadata>();
        try
        {
            string dir = Environment.GetEnvironmentVariable("CODEX_SQLITE_HOME") is { Length: > 0 } location
                ? location : root;
            var db = new DirectoryInfo(dir).EnumerateFiles("state_*.sqlite")
                .Where(file => Regex.IsMatch(file.Name, @"^state_\d+\.sqlite$"))
                .OrderByDescending(file => file.LastWriteTimeUtc).FirstOrDefault();
            if (db == null) return result;
            using var connection = new SqliteConnection(new SqliteConnectionStringBuilder
            {
                DataSource = db.FullName, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
            }.ToString());
            connection.Open();
            try { catalog.LoadProjects(connection); }
            catch (Exception ex) when (ex is SqliteException or InvalidCastException)
            {
                notices.Add("部分项目已按目录分组");
            }
            using var command = connection.CreateCommand();
            command.CommandText = "PRAGMA table_info(threads)";
            var columns = new HashSet<string>();
            using (var schema = command.ExecuteReader())
                while (schema.Read()) columns.Add(schema.GetString(1));
            string Field(string field) => columns.Contains(field) ? $"coalesce({field}, '')" : "''";
            command.CommandText = $"""
                SELECT id, {Field("name")}, substr({Field("title")},1,320), {Field("cwd")},
                       {Field("model_provider")}, updated_at, archived, {Field("source")}, {Field("project_id")}
                FROM threads
                """;
            using var rows = command.ExecuteReader();
            while (rows.Read())
            {
                if (!Guid.TryParse(rows.GetString(0), out var id)) continue;
                var name = rows.GetString(1);
                var title = string.IsNullOrWhiteSpace(name) ? rows.GetString(2) : name;
                var time = rows.IsDBNull(5) ? 0 : rows.GetInt64(5);
                var updated = time is > 0 and < 253402300800
                    ? DateTimeOffset.FromUnixTimeSeconds(time).LocalDateTime : DateTime.MinValue;
                result[id] = new Metadata(title, rows.GetString(3), rows.GetString(4),
                    updated, rows.GetBoolean(6), rows.GetString(7).Contains("subagent", StringComparison.OrdinalIgnoreCase),
                    rows.GetString(8));
            }
        }
        catch (Exception ex) when (ex is SqliteException or IOException or UnauthorizedAccessException or InvalidCastException)
        {
            notices.Add("索引暂时不可用，请按 F5 重试");
            return null;
        }
        return result;
    }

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
        var index = LoadIndex(root, catalog, notices);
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
                if (chats.TryGetValue(id, out var existing) && !existing.File.EndsWith(".zst")) continue;
                var meta = index?.GetValueOrDefault(id);
                string title = names.GetValueOrDefault(id) ?? meta?.Title ?? "";
                bool archived = meta?.Archived ?? folder == "archived_sessions";
                DateTime time = meta?.Updated ?? DateTime.MinValue;
                string cwd = meta?.Directory ?? "";
                string provider = meta?.Provider ?? "";
                bool agent = meta?.IsAgent ?? false;
                if (meta == null || string.IsNullOrWhiteSpace(title) && !agent)
                {
                    try
                    {
                        var head = Transcript.ReadHeader(file.FullName, string.IsNullOrWhiteSpace(title));
                        if (meta == null)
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
                if (time == DateTime.MinValue) time = file.LastWriteTime;
                if (string.IsNullOrWhiteSpace(title)) title = (agent ? "子任务" : "本地会话") + $" · {time:yyyy-MM-dd HH:mm}";
                if (cwd.StartsWith(@"\\?\UNC\")) cwd = @"\\" + cwd[8..];
                else if (cwd.StartsWith(@"\\?\")) cwd = cwd[4..];
                chats[id] = new Chat(id, file.FullName, CleanTitle(title), cwd, provider,
                                     time, archived, agent, meta != null, catalog.Resolve(id, meta?.ProjectId, cwd));
            }
        }
        if (unreadable > 0) notices.Add($"{unreadable} 份记录的标题暂时不可读");
        ProjectCatalog.DistinguishNames(chats.Values);
        return new(chats.Values.OrderByDescending(c => c.Updated).ToList(), string.Join(" · ", notices), index == null);
    }
}
