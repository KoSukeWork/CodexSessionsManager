using System.IO;
using System.Text.Json;
using Microsoft.Data.Sqlite;
using ZstdSharp;

namespace CodexHistory;

internal sealed class ProviderReview
{
    private sealed record Snapshot(long Size, long Time, string Header, string? Index, string? Desktop, string? Dev);
    private readonly Dictionary<Guid, Snapshot> snapshots = [];
    private readonly string root;
    private readonly string database;
    private readonly string[] catalogs;
    public string Provider { get; }
    public List<Chat> Targets { get; } = [];
    public List<DeleteReview.Entry> Entries { get; } = [];
    public int Blocked { get; private set; }

    private ProviderReview(string home, string provider)
    {
        root = home;
        Provider = provider;
        database = HistoryStore.MainStateFiles(root).First();
        catalogs = Catalogs();
    }

    private string[] Catalogs() => new[] { "codex.db", "codex-dev.db" }
        .Select(name => Path.Combine(root, "sqlite", name)).Where(File.Exists).ToArray();

    private SqliteConnection Open(bool write)
    {
        if (HistoryStore.MainStateFiles(root).First() != database || !catalogs.SequenceEqual(Catalogs()))
            throw new IOException("索引位置已变化，请刷新。");
        var db = new SqliteConnection(new SqliteConnectionStringBuilder
        {
            DataSource = database, Mode = write ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadOnly,
            Pooling = false, DefaultTimeout = 2
        }.ToString());
        try
        {
            db.Open();
            for (int i = 0; i < catalogs.Length; i++)
            {
                using var cmd = db.CreateCommand();
                cmd.CommandText = $"ATTACH DATABASE $path AS cache{i}";
                cmd.Parameters.AddWithValue("$path", catalogs[i]);
                cmd.ExecuteNonQuery();
            }
            return db;
        }
        catch { db.Dispose(); throw; }
    }

    private static string RewriteHeader(Stream input, Guid id, Stream? output = null, string? target = null)
    {
        using var line = new MemoryStream();
        int b;
        while ((b = input.ReadByte()) >= 0 && b != 10)
        {
            if (line.Length >= 16 * 1024 * 1024) throw new InvalidDataException("正文头过大。");
            line.WriteByte((byte)b);
        }
        var bytes = line.GetBuffer().AsSpan(0, (int)line.Length);
        using var doc = JsonDocument.Parse(bytes.ToArray(), new JsonDocumentOptions { AllowDuplicateProperties = false });
        var entry = doc.RootElement;
        if (entry.StringValue("type") != "session_meta" || !entry.TryGetProperty("payload", out var meta) ||
            !Guid.TryParse(meta.StringValue("id"), out var recorded) || recorded != id ||
            (meta.StringValue("session_id") is { Length: > 0 } sid && (!Guid.TryParse(sid, out var session) || session != id)))
            throw new InvalidDataException("正文头与会话 ID 不匹配。");
        var provider = meta.StringValue("model_provider");
        if (provider.Length == 0) throw new InvalidDataException("正文头没有提供商。");
        if (output == null) return provider;

        // Replace just the JSON string token, preserving all other bytes including CRLF.
        var reader = new Utf8JsonReader(bytes);
        while (reader.Read())
        {
            if (reader.TokenType != JsonTokenType.PropertyName || reader.CurrentDepth != 1) continue;
            bool payload = reader.ValueTextEquals("payload");
            reader.Read();
            if (!payload) { reader.Skip(); continue; }
            while (reader.Read() && reader.TokenType == JsonTokenType.PropertyName)
            {
                bool match = reader.ValueTextEquals("model_provider");
                reader.Read();
                if (!match) { reader.Skip(); continue; }
                output.Write(bytes[..(int)reader.TokenStartIndex]);
                output.Write(JsonSerializer.SerializeToUtf8Bytes(target));
                output.Write(bytes[(int)reader.BytesConsumed..]);
                if (b == 10) output.WriteByte(10);
                input.CopyTo(output);
                return provider;
            }
        }
        throw new InvalidDataException("正文格式不支持。");
    }

    private static string ReadFile(Chat chat, Stream source, Stream? destination = null, string? target = null)
    {
        bool compressed = chat.File!.EndsWith(".zst", StringComparison.OrdinalIgnoreCase);
        using var decoder = compressed ? new DecompressionStream(source, leaveOpen: true) : null;
        using var encoder = compressed && destination != null ? new CompressionStream(destination, leaveOpen: true) : null;
        using var input = new BufferedStream((Stream?)decoder ?? source, 65536);
        return RewriteHeader(input, chat.Id, (Stream?)encoder ?? destination, target);
    }

    private Snapshot Inspect(Chat chat, SqliteConnection db, SqliteTransaction? tx = null)
    {
        var file = new FileInfo(chat.File!);
        string folder = Path.GetFullPath(Path.Combine(root, chat.Archived ? "archived_sessions" : "sessions")) + Path.DirectorySeparatorChar;
        if (!file.FullName.StartsWith(folder, StringComparison.OrdinalIgnoreCase) ||
            !file.Exists || file.Attributes.HasFlag(FileAttributes.ReparsePoint))
            throw new IOException("正文位置异常，请刷新。");
        for (var dir = file.Directory; dir != null && dir.FullName.Length >= folder.Length - 1; dir = dir.Parent)
            if (dir.Attributes.HasFlag(FileAttributes.ReparsePoint)) throw new IOException("不处理链接目录。");
        using var cmd = db.CreateCommand();
        cmd.Transaction = tx;
        cmd.Parameters.AddWithValue("$id", chat.Id.ToString());
        cmd.CommandText = "SELECT model_provider,rollout_path,archived FROM threads WHERE id=$id";
        string? primary = null;
        using (var row = cmd.ExecuteReader())
        {
            if (row.Read() != chat.Indexed) throw new IOException("索引状态已变化。");
            if (chat.Indexed)
            {
                if (row.GetBoolean(2) != chat.Archived) throw new IOException("归档状态已变化。");
                primary = row.GetString(0);
                string path = HistoryStore.CleanDirectory(row.GetString(1));
                if (!file.FullName.Equals(path, StringComparison.OrdinalIgnoreCase) &&
                    !(file.FullName.Equals(path + ".zst", StringComparison.OrdinalIgnoreCase) && !File.Exists(path)))
                    throw new IOException("正文与主索引的路径不一致。");
            }
        }
        string? Cache(int i)
        {
            if (i >= catalogs.Length) return null;
            cmd.CommandText = $"SELECT coalesce(model_provider,'') FROM cache{i}.local_thread_catalog WHERE host_id='local' AND thread_id=$id";
            using var rows = cmd.ExecuteReader();
            if (!rows.Read()) return null;
            var value = rows.GetString(0);
            if (rows.Read()) throw new IOException("目录中存在重复记录。");
            return value;
        }
        using var stream = file.Open(FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
        return new(file.Length, file.LastWriteTimeUtc.Ticks, ReadFile(chat, stream), primary, Cache(0), Cache(1));
    }

    private bool Matches(Snapshot s) => s.Header == Provider && (s.Index == null || s.Index == Provider) &&
        (s.Desktop == null || s.Desktop == Provider) && (s.Dev == null || s.Dev == Provider);

    public static async Task<ProviderReview> Prepare(string root, List<Chat> selection)
    {
        var config = await CodexServer.ProvidersAsync(root);
        var review = new ProviderReview(root, config.Default);
        using var db = review.Open(false);
        var unchanged = new List<DeleteReview.Entry>();
        foreach (var chat in selection)
        {
            try
            {
                var s = review.Inspect(chat, db);
                string detail = $"正文 {s.Header} · " + (s.Index == null ? "未索引" : $"索引 {s.Index}") +
                    (s.Desktop == null ? "" : $" · 目录 {s.Desktop}") + (s.Dev == null ? "" : $" · 开发版 {s.Dev}");
                if (review.Matches(s)) unchanged.Add(new(chat.Title, "一致，跳过 · " + detail, false));
                else
                {
                    review.Targets.Add(chat);
                    review.snapshots.Add(chat.Id, s);
                    string status = !config.Names.Contains(s.Header) ? "正文提供商未见配置 · " :
                        s.Index != null && s.Header != s.Index || s.Desktop != null && s.Desktop != s.Header ||
                        s.Dev != null && s.Dev != s.Header ? "记录不一致 · " : "";
                    review.Entries.Add(new(chat.Title, $"{status}{detail} → {review.Provider}\n{chat.Folder} · {chat.Id}", false));
                }
            }
            catch (Exception ex) when (Transcript.IsFileError(ex) || ex is InvalidCastException)
            {
                review.Blocked++;
                review.Entries.Add(new(chat.Title, "跳过 · " + (ex is JsonException ? "正文头无效" : ex.Message), false));
            }
        }
        review.Entries.AddRange(unchanged);
        return review;
    }

    private void Change(Chat chat)
    {
        var before = snapshots[chat.Id];
        string file = chat.File!;
        string temp = file + "." + Guid.NewGuid().ToString("N") + ".tmp";
        string original = temp + ".old";
        bool swapped = false;
        try
        {
            using var guard = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
            if (before.Header != Provider)
            {
                using var output = new FileStream(temp, FileMode.CreateNew, FileAccess.Write, FileShare.None);
                using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.Read | FileShare.Delete);
                if (ReadFile(chat, input, output, Provider) != before.Header) throw new IOException("正文已变化。");
                output.Flush(true);
            }
            using var db = Open(true);
            using var tx = db.BeginTransaction();
            if (Inspect(chat, db, tx) != before) throw new IOException("确认后记录已变化，请刷新。");
            using var cmd = db.CreateCommand();
            cmd.Transaction = tx;
            cmd.Parameters.AddWithValue("$id", chat.Id.ToString());
            cmd.Parameters.AddWithValue("$provider", Provider);
            if (before.Index != null && before.Index != Provider)
            {
                cmd.CommandText = "UPDATE threads SET model_provider=$provider WHERE id=$id";
                if (cmd.ExecuteNonQuery() != 1) throw new IOException("主索引更新失败。");
            }
            for (int i = 0; i < catalogs.Length; i++)
            {
                if ((i == 0 ? before.Desktop : before.Dev) is not string old || old == Provider) continue;
                cmd.CommandText = $"UPDATE cache{i}.local_thread_catalog SET model_provider=$provider WHERE host_id='local' AND thread_id=$id";
                if (cmd.ExecuteNonQuery() != 1) throw new IOException("目录更新失败。");
            }
            if (before.Header != Provider)
            {
                File.Replace(temp, file, original);
                swapped = true;
            }
            if (!Matches(Inspect(chat, db, tx))) throw new IOException("写入后核对失败。");
            tx.Commit();
            swapped = false;
        }
        catch
        {
            if (swapped) File.Replace(original, file, null);
            throw;
        }
        finally { File.Delete(temp); }
        File.Delete(original);
    }

    public async Task<OperationResult> Run(IProgress<int> progress, CancellationToken stop)
    {
        if ((await CodexServer.ProvidersAsync(root)).Default != Provider) throw new IOException("默认提供商已变化，请重新检查。");
        var errors = new Dictionary<Guid, string>();
        int done = 0;
        foreach (var chat in Targets)
        {
            if (stop.IsCancellationRequested) break;
            try { Change(chat); }
            catch (IOException ex) when ((ex.HResult & 0xffff) is 32 or 33)
            {
                errors[chat.Id] = "会话正在使用中，请关闭目标会话后重试。";
            }
            catch (Exception ex) { errors[chat.Id] = ex.Message; }
            progress.Report(++done);
        }
        return new(HistoryStore.Scan(root), done - errors.Count, Targets.Count - done, errors);
    }
}
