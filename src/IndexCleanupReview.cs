using Microsoft.Data.Sqlite;
using System.IO;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace CodexHistory;

// Local catalog cleanup never calls Codex or deletes a rollout. Each confirmed
// ID gets a separate transaction across its reviewed auxiliary databases.
internal sealed class IndexCleanupReview
{
    private readonly string root;
    private readonly string primary;
    private readonly Dictionary<Guid, string[]> fingerprints = [];
    private readonly List<DeleteReview.Entry> entries = [];
    public IReadOnlyList<DeleteReview.Entry> Entries => entries;
    public IReadOnlyList<Chat> Targets { get; }
    public int RowCount => fingerprints.Values.Sum(rows => rows.Length);

    private IndexCleanupReview(string home, Chat[] targets)
    {
        root = Path.GetFullPath(home);
        primary = HistoryStore.MainStateFiles(root).FirstOrDefault() ?? throw new IOException("找不到当前主索引，无法核对。");
        Targets = Array.AsReadOnly(targets);
    }

    public static IndexCleanupReview Prepare(string root, IEnumerable<Chat> selection)
    {
        var targets = selection.DistinctBy(c => c.Id).ToArray();
        if (targets.Length == 0 || targets.Any(c => !c.CanCleanIndex))
            throw new InvalidOperationException("只能清理缺少正文、且不在当前主索引中的旧索引或目录缓存。");
        var review = new IndexCleanupReview(root, targets);
        var current = review.Scan();
        foreach (var chat in targets)
        {
            CheckRecord(chat, current);
            var locations = chat.Info!.CleanupLocations!;
            review.CheckPaths(locations);
            using var db = Open(locations, write: false);
            review.fingerprints.Add(chat.Id, locations.Select((loc, i) => Fingerprint(db, null, loc, i)).ToArray());
            review.entries.Add(new(chat.Title, $"{chat.Info.Sources.Replace("\n", "  /  ")}\n{chat.Id}", false));
        }
        return review;
    }

    private Dictionary<Guid, Chat> Scan()
    {
        var inventory = HistoryStore.Scan(root);
        if (inventory.IndexReadFailed) throw new IOException("无法读取主索引，请按 F5 重新核对。");
        return inventory.Chats.ToDictionary(c => c.Id);
    }

    private static void CheckRecord(Chat expected, Dictionary<Guid, Chat> current)
    {
        if (!current.TryGetValue(expected.Id, out var found) || !found.CanCleanIndex ||
            !expected.Info!.CleanupLocations!.SequenceEqual(found.Info!.CleanupLocations!) ||
            expected.Title != found.Title || expected.Updated != found.Updated ||
            expected.Info.Excerpt != found.Info.Excerpt || expected.Info.Sources != found.Info.Sources)
            throw new IOException($"「{expected.Title}」已变化，请刷新后核对。");
    }

    private void CheckPaths(IndexLocation[] locations)
    {
        string dir = Path.Combine(root, "sqlite");
        if (File.GetAttributes(dir).HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("无法核实本地数据库目录链接。");
        var protectedFiles = HistoryStore.MainStateFiles(root).ToArray();
        if (protectedFiles.FirstOrDefault() != primary) throw new IOException("主索引已变化，请刷新。");
        foreach (var loc in locations)
        {
            string name = Path.GetFileName(loc.File);
            bool known = loc.Desktop ? name is "codex.db" or "codex-dev.db" : Regex.IsMatch(name, @"^state_\d+\.sqlite$");
            if (!known || !string.Equals(Path.GetDirectoryName(loc.File), dir, StringComparison.OrdinalIgnoreCase) ||
                protectedFiles.Contains(loc.File, StringComparer.OrdinalIgnoreCase) ||
                File.GetAttributes(loc.File).HasFlag(FileAttributes.ReparsePoint))
                throw new IOException("无法核实旧索引或缓存的文件位置。");
            if (!string.IsNullOrWhiteSpace(loc.RolloutPath))
            {
                var path = HistoryStore.CleanDirectory(loc.RolloutPath);
                if (File.Exists(path) || File.Exists(path.EndsWith(".zst", StringComparison.OrdinalIgnoreCase)
                    ? path[..^4] : path + ".zst"))
                    throw new IOException("索引指向的正文文件仍存在，已阻止清理。");
            }
        }
    }

    private static SqliteConnection Open(IndexLocation[] locations, bool write)
    {
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = locations[0].File, Mode = write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Pooling = false, ForeignKeys = true, DefaultTimeout = 1
        }.ToString());
        try
        {
            db.Open();
            using var cmd = db.CreateCommand();
            cmd.CommandText = "PRAGMA trusted_schema=OFF";
            cmd.ExecuteNonQuery();
            for (int i = 1; i < locations.Length; i++)
            {
                cmd.CommandText = $"ATTACH DATABASE $file AS aux{i}";
                cmd.Parameters.Clear();
                // SQLite inherits the connection's open flags. Use the native
                // path so spaces, non-ASCII names and literal '#' stay intact.
                cmd.Parameters.AddWithValue("$file", locations[i].File);
                cmd.ExecuteNonQuery();
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static string Where(IndexLocation location, int i)
    {
        string schema = i == 0 ? "main" : $"aux{i}";
        return location.Desktop
            ? $"{schema}.local_thread_catalog WHERE thread_id = $id COLLATE NOCASE"
            : $"{schema}.threads WHERE id = $id COLLATE NOCASE";
    }

    private static string Fingerprint(SqliteConnection db, SqliteTransaction? transaction, IndexLocation loc, int i)
    {
        using var cmd = db.CreateCommand();
        cmd.Transaction = transaction;
        cmd.CommandText = "SELECT * FROM " + Where(loc, i);
        cmd.Parameters.AddWithValue("$id", loc.Key);
        using var rows = cmd.ExecuteReader();
        if (!rows.Read()) throw new IOException("待清理的记录已不存在。");
        var values = new object[rows.FieldCount];
        rows.GetValues(values);
        if (rows.Read()) throw new IOException("同一索引中有多条同名 ID，无法确定清理范围。");
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(values)));
    }

    private void CheckStillMissing(Guid id)
    {
        using var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = primary, Mode = SqliteOpenMode.ReadOnly, Pooling = false, DefaultTimeout = 1
        }.ToString());
        db.Open();
        using var cmd = db.CreateCommand();
        cmd.CommandText = "SELECT 1 FROM threads WHERE id = $id COLLATE NOCASE LIMIT 1";
        cmd.Parameters.AddWithValue("$id", id.ToString());
        if (cmd.ExecuteScalar() != null) throw new IOException("会话已回到主索引。");
        foreach (string folder in new[] { "sessions", "archived_sessions" })
        {
            string path = Path.Combine(root, folder);
            if (Directory.Exists(path) && Directory.EnumerateFiles(path, $"*{id}.jsonl*",
                new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = false,
                    AttributesToSkip = FileAttributes.ReparsePoint }).Any())
                throw new IOException("已重新找到正文文件。");
        }
    }

    private void Clean(Chat chat, CancellationToken stop)
    {
        var locations = chat.Info!.CleanupLocations!;
        CheckPaths(locations);
        using var db = Open(locations, write: true);
        using var tx = db.BeginTransaction();
        for (int i = 0; i < locations.Length; i++)
            if (Fingerprint(db, tx, locations[i], i) != fingerprints[chat.Id][i])
                throw new IOException("确认后本地记录发生变化，已跳过。");
        CheckStillMissing(chat.Id);
        for (int i = 0; i < locations.Length; i++)
        {
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.CommandText = "DELETE FROM " + Where(locations[i], i);
            cmd.Parameters.AddWithValue("$id", locations[i].Key);
            if (cmd.ExecuteNonQuery() != 1) throw new IOException("本地记录数量变化，已取消本条清理。");
        }
        using var count = db.CreateCommand();
        count.Transaction = tx;
        count.CommandText = "SELECT total_changes()";
        if (Convert.ToInt64(count.ExecuteScalar()) != locations.Length)
            throw new IOException("检测到其他关联数据会被修改，已取消本条清理。");
        stop.ThrowIfCancellationRequested();
        tx.Commit();
    }

    public OperationResult Run(IProgress<int> progress, CancellationToken stop)
    {
        var current = Scan();
        var errors = new Dictionary<Guid, string>();
        int done = 0;
        foreach (var chat in Targets)
        {
            if (stop.IsCancellationRequested) break;
            try
            {
                CheckRecord(chat, current);
                Clean(chat, stop);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested) { break; }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or SqliteException)
            {
                errors[chat.Id] = ex.Message;
            }
            progress.Report(++done);
        }
        var after = HistoryStore.Scan(root);
        if (after.IndexReadFailed) throw new IOException("无法核实清理结果，请刷新。");
        var remaining = after.Chats.Select(c => c.Id).ToHashSet();
        foreach (var chat in Targets.Take(done))
            if (remaining.Contains(chat.Id))
                errors.TryAdd(chat.Id, "刷新后仍有记录，目录缓存可能已重新同步。");
        return new(after, done - errors.Count, Targets.Count - done, errors);
    }
}
