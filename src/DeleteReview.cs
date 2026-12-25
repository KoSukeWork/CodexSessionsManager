using System.IO;
using Microsoft.Data.Sqlite;

namespace CodexHistory;

// Snapshot only archived, local rollouts. A desktop catalog hit alone cannot
// authorize deletion. Codex itself handles deleting each root and its descendants.
public sealed class DeleteReview
{
    public sealed record Entry(string Title, string Detail, bool Child);
    private sealed record Stamp(Guid Id, string File, long Size, long LastWrite, long Updated, string Title);

    private readonly string database;
    private readonly string archive;
    private readonly Dictionary<Guid, Stamp[]> snapshots = [];
    private readonly List<Entry> entries = [];
    public IReadOnlyList<Entry> Entries => entries;
    public int ChildCount => entries.Count(e => e.Child);
    public IReadOnlyList<Chat> Targets { get; }

    private DeleteReview(string root, Chat[] targets)
    {
        database = HistoryStore.MainStateFiles(root).FirstOrDefault() ?? throw new IOException("找不到主索引。");
        archive = Path.GetFullPath(Path.Combine(root, "archived_sessions")) + Path.DirectorySeparatorChar;
        Targets = Array.AsReadOnly(targets);
    }

    public static DeleteReview Prepare(string root, IEnumerable<Chat> selection)
    {
        var targets = selection.DistinctBy(c => c.Id).ToArray();
        if (targets.Length == 0 || targets.Any(c => !HistoryOperations.AppliesTo(c, HistoryAction.Delete)))
            throw new InvalidOperationException("只能删除「归档」中的会话。");
        var review = new DeleteReview(root, targets);
        using var db = review.Open();
        var seen = new HashSet<Guid>();
        foreach (var chat in targets)
        {
            var group = review.ReadGroup(db, chat);
            if (group.Any(s => !seen.Add(s.Id))) throw new IOException("所选会话存在重叠的子任务，请分开处理。");
            review.snapshots.Add(chat.Id, group);
            review.entries.Add(new(chat.Title, $"{chat.Project.Label}  ·  {chat.UpdatedLabel}  ·  {chat.Id}", false));
            foreach (var child in group.Where(s => s.Id != chat.Id))
                review.entries.Add(new(string.IsNullOrWhiteSpace(child.Title) ? "未命名子任务" : child.Title,
                    $"关联子任务  ·  {child.Id}", true));
        }
        return review;
    }

    private SqliteConnection Open()
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        try { db.Open(); return db; }
        catch { db.Dispose(); throw; }
    }

    private Stamp[] ReadGroup(SqliteConnection db, Chat chat)
    {
        using var query = db.CreateCommand();
        query.CommandText = """
            WITH RECURSIVE related(id) AS (
              SELECT $id
              UNION
              SELECT child_thread_id FROM thread_spawn_edges JOIN related ON parent_thread_id = related.id
            )
            SELECT related.id, archived, rollout_path, updated_at, substr(title,1,300)
            FROM related LEFT JOIN threads ON threads.id = related.id
            ORDER BY related.id
            """;
        query.Parameters.AddWithValue("$id", chat.Id.ToString());
        using var rows = query.ExecuteReader();
        var result = new List<Stamp>();
        while (rows.Read())
        {
            if (!Guid.TryParse(rows.GetString(0), out var id) || rows.IsDBNull(1) || !rows.GetBoolean(1) || rows.IsDBNull(2))
                throw new IOException($"「{chat.Title}」或其子任务未归档或缺少索引，请刷新后核对。");
            var path = Path.GetFullPath(HistoryStore.CleanDirectory(rows.GetString(2)));
            if (!path.StartsWith(archive, StringComparison.OrdinalIgnoreCase))
                throw new IOException("会话文件不在当前归档目录内，已阻止删除。");
            for (var dir = new FileInfo(path).Directory; dir != null &&
                 dir.FullName.Length >= archive.Length - 1; dir = dir.Parent)
                if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint))
                    throw new IOException("归档目录包含链接，无法确认文件位置。");
            // Older databases can still point to .jsonl after compression.
            if (path.EndsWith(".jsonl", StringComparison.OrdinalIgnoreCase) && !File.Exists(path)) path += ".zst";
            var file = new FileInfo(path);
            if (!file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint) ||
                !(file.Name.EndsWith($"{id}.jsonl", StringComparison.OrdinalIgnoreCase) ||
                  file.Name.EndsWith($"{id}.jsonl.zst", StringComparison.OrdinalIgnoreCase)) ||
                (id == chat.Id && !string.Equals(file.FullName, chat.File, StringComparison.OrdinalIgnoreCase)))
                throw new IOException($"「{chat.Title}」或其子任务的归档文件无法核实，请按 F5 刷新。");
            result.Add(new(id, file.FullName, file.Length, file.LastWriteTimeUtc.Ticks,
                rows.IsDBNull(3) ? 0 : rows.GetInt64(3), rows.IsDBNull(4) ? "" : rows.GetString(4)));
        }
        return result.ToArray();
    }

    internal void Validate(string root, Chat current)
    {
        if (!HistoryOperations.AppliesTo(current, HistoryAction.Delete) ||
            !string.Equals(archive, Path.GetFullPath(Path.Combine(root, "archived_sessions")) + Path.DirectorySeparatorChar,
                StringComparison.OrdinalIgnoreCase) ||
            HistoryStore.MainStateFiles(root).FirstOrDefault() != database ||
            !snapshots.TryGetValue(current.Id, out var expected))
            throw new IOException("归档状态或主索引已变化，请刷新后重试。");
        using var db = Open();
        if (!expected.SequenceEqual(ReadGroup(db, current)))
            throw new IOException("确认后会话或关联子任务有变化，已跳过。");
    }

    internal bool Removed(Guid id, Dictionary<Guid, Chat> remaining) =>
        File.Exists(database) &&
        snapshots[id].All(s => !File.Exists(s.File) &&
            (!remaining.TryGetValue(s.Id, out var chat) || (!chat.Indexed && chat.File == null)));
}
