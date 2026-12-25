using Microsoft.Data.Sqlite;
using System.IO;
using System.Text.RegularExpressions;

namespace CodexHistory;

public static partial class HistoryStore
{
    private sealed record Metadata(string Title, string Directory, string Provider, DateTime Updated,
        bool Archived, bool IsAgent, string ProjectId, bool InMainIndex, IndexInfo Info);

    private sealed record Database(string Path, string Label, bool Main = false, bool Desktop = false, bool Auxiliary = false);

    private static IEnumerable<string> StateFiles(string directory) =>
        new DirectoryInfo(directory).EnumerateFiles("state_*.sqlite")
            .Where(f => Regex.IsMatch(f.Name, @"^state_\d+\.sqlite$"))
            .OrderByDescending(f => f.LastWriteTimeUtc).Select(f => f.FullName);

    internal static IEnumerable<string> MainStateFiles(string root) => StateFiles(
        Environment.GetEnvironmentVariable("CODEX_SQLITE_HOME") is { Length: > 0 } location ? location : root);

    // A directory cache can retain a title after a session disappears. Only the
    // current state database determines whether a local rollout is indexed.
    private static Dictionary<Guid, Metadata> ReadIndexes(string root, ProjectCatalog projects,
        List<string> notices, out bool mainFailed)
    {
        var merged = new Dictionary<Guid, Metadata>();
        mainFailed = false;
        string sqlite = Path.Combine(root, "sqlite");
        var sources = new List<Database>();
        try
        {
            foreach (var file in MainStateFiles(root))
            {
                bool main = sources.Count == 0;
                sources.Add(new(file, (main ? "主索引" : "旧版索引") + " · " + Path.GetFileName(file), Main: main));
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            mainFailed = true;
            notices.Add("主索引目录不可用，请按 F5 重试");
        }

        sources.Add(new(Path.Combine(sqlite, "codex.db"), "桌面版目录 · sqlite/codex.db", Desktop: true, Auxiliary: true));
        try
        {
            if (Directory.Exists(sqlite))
                foreach (var file in StateFiles(sqlite))
                    sources.Add(new(file, "旧版索引 · sqlite/" + Path.GetFileName(file), Auxiliary: true));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            notices.Add("旧版索引目录暂时不可用");
        }
        sources.Add(new(Path.Combine(sqlite, "codex-dev.db"), "开发版目录 · sqlite/codex-dev.db", Desktop: true, Auxiliary: true));

        foreach (var source in sources.DistinctBy(s => Path.GetFullPath(s.Path), StringComparer.OrdinalIgnoreCase))
        {
            if (!source.Main && !File.Exists(source.Path)) continue;
            try
            {
                // Read each source completely before merging. A busy optional database
                // must not invalidate the main index or expose half of a result set.
                var entries = ReadDatabase(source, projects, notices);
                foreach (var (id, item) in entries)
                {
                    if (merged.TryAdd(id, item)) continue;
                    var first = merged[id];
                    merged[id] = first with
                    {
                        Title = Prefer(first.Title, item.Title),
                        Directory = Prefer(first.Directory, item.Directory),
                        Provider = Prefer(first.Provider, item.Provider),
                        Updated = first.Updated == DateTime.MinValue ? item.Updated : first.Updated,
                        ProjectId = Prefer(first.ProjectId, item.ProjectId),
                        Info = new(first.Info.Sources + "\n" + item.Info.Sources,
                            Prefer(first.Info.Excerpt, item.Info.Excerpt),
                            Prefer(first.Info.RecordedPath, item.Info.RecordedPath),
                            first.Info.ChatGpt || item.Info.ChatGpt)
                        {
                            CleanupLocations = first.Info.CleanupLocations is { } a && item.Info.CleanupLocations is { } b
                                ? [.. a, .. b] : null
                        }
                    };
                }
            }
            catch (Exception ex) when (ex is SqliteException or IOException or InvalidDataException or UnauthorizedAccessException
                or InvalidCastException or FormatException or OverflowException)
            {
                if (source.Main) mainFailed = true;
                notices.Add($"{Path.GetFileName(source.Path)} 暂时不可用，请按 F5 重试");
            }
        }
        return merged;
    }

    private static string Prefer(string first, string fallback) =>
        string.IsNullOrWhiteSpace(first) ? fallback : first;

    private static DateTime IndexTime(double value)
    {
        // Desktop catalogs can use fractional Unix seconds or milliseconds.
        if (value >= 1e11) value /= 1000;
        return value is > 0 and < 253402300800
            ? DateTimeOffset.FromUnixTimeSeconds((long)value).LocalDateTime : DateTime.MinValue;
    }

    private static Dictionary<Guid, Metadata> ReadDatabase(Database source, ProjectCatalog projects, List<string> notices)
    {
        var result = new Dictionary<Guid, Metadata>();
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = source.Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        db.Open();
        if (source.Main)
        {
            try { projects.LoadProjects(db); }
            catch (Exception ex) when (ex is SqliteException or InvalidCastException)
            {
                notices.Add("部分项目已按目录分组");
            }
        }
        string table = source.Desktop ? "local_thread_catalog" : "threads";
        string key = source.Desktop ? "thread_id" : "id";
        using var command = db.CreateCommand();
        command.CommandText = $"PRAGMA table_info({table})";
        var columns = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        using (var schema = command.ExecuteReader())
            while (schema.Read()) columns.Add(schema.GetString(1));
        if (!columns.Contains(key))
        {
            if (source.Main) throw new InvalidDataException("主索引缺少会话表");
            return result;
        }
        string Field(string name, string fallback = "''") =>
            columns.Contains(name) ? $"coalesce({name}, {fallback})" : fallback;
        var title = source.Desktop ? "display_title" : "title";
        var time = source.Desktop ? "source_updated_at" : "updated_at";
        var kind = source.Desktop ? "source_kind" : "source";
        command.CommandText = $"""
            SELECT {key}, substr({Field("name")},1,320), substr({Field(title)},1,320),
                   {Field("cwd")}, {Field("model_provider")}, {Field(time, "0")} AS entry_time, {Field("archived", "0")},
                   {Field(kind)}, {Field("project_id")}, {Field("rollout_path")},
                   substr({Field("preview")},1,2001), substr({Field("first_user_message")},1,2001)
            FROM {table} ORDER BY entry_time DESC
            """;
        using var rows = command.ExecuteReader();
        while (rows.Read())
        {
            if (!Guid.TryParse(rows.GetString(0), out var id)) continue;
            var sourceKind = rows.GetString(7);
            bool chatGpt = sourceKind.Equals("chatgpt", StringComparison.OrdinalIgnoreCase);
            string excerpt = Prefer(rows.GetString(10), rows.GetString(11)).Trim();
            if (excerpt.Length > 2000) excerpt = excerpt[..2000] + "…";
            if (result.TryGetValue(id, out var duplicate))
            {
                // Two different hosts may have entries with the same conversation ID.
                result[id] = duplicate with { Info = duplicate.Info with { CleanupLocations = null } };
                continue;
            }
            var info = new IndexInfo((chatGpt ? "ChatGPT · " : "") + source.Label, excerpt, rows.GetString(9), chatGpt)
            {
                CleanupLocations = source.Auxiliary
                    ? [new(Path.GetFullPath(source.Path), source.Desktop, rows.GetString(0), rows.GetString(9))] : null
            };
            result.TryAdd(id, new(Prefer(rows.GetString(1), rows.GetString(2)), rows.GetString(3),
                rows.GetString(4), IndexTime(rows.GetDouble(5)), rows.GetBoolean(6),
                sourceKind.Contains("subagent", StringComparison.OrdinalIgnoreCase),
                rows.GetString(8), source.Main, info));
        }
        return result;
    }
}
