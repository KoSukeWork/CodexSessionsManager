using System.IO;

namespace CodexHistory;

public sealed record OperationResult(Inventory Inventory, int Succeeded, int Skipped, Dictionary<Guid, string> Errors);

public static class HistoryOperations
{
    public static bool AppliesTo(Chat chat, HistoryAction action) => chat.File != null && action switch
    {
        HistoryAction.Index => !chat.Indexed,
        HistoryAction.Archive => !chat.Archived,
        HistoryAction.Unarchive => chat.Archived,
        HistoryAction.Delete => chat.Section == ChatSection.Archived,
        _ => false
    };

    private static bool ReachedTarget(Chat chat, HistoryAction action) => chat.File != null && chat.Indexed &&
        (action == HistoryAction.Index || chat.Archived == (action == HistoryAction.Archive));

    public static async Task<OperationResult> RunAsync(string root, IReadOnlyList<Chat> selection, HistoryAction action,
        IProgress<int> progress, CancellationToken stop, DeleteReview? review = null)
    {
        bool deleting = action == HistoryAction.Delete;
        if (deleting && (review == null || !selection.SequenceEqual(review.Targets)))
            throw new InvalidOperationException("请先核对要永久删除的归档会话。");
        var requests = selection.Where(c => AppliesTo(c, action)).DistinctBy(c => c.Id).ToList();
        if (requests.Count == 0) throw new ArgumentException("请选择可处理的会话。");
        var before = HistoryStore.Scan(root);
        if (before.IndexReadFailed) throw new IOException(before.Notice);
        var current = before.Chats.ToDictionary(c => c.Id);
        var errors = new Dictionary<Guid, string>();
        int processed = 0;
        await using (var server = new CodexServer(root))
        {
            await server.InitializeAsync();
            foreach (var item in requests)
            {
                if (stop.IsCancellationRequested) break;
                try
                {
                    if (!current.TryGetValue(item.Id, out var chat) || chat.File == null)
                        errors[item.Id] = "本地文件不存在，请刷新列表。";
                    else if (deleting)
                    {
                        try { review!.Validate(root, chat); }
                        catch (Exception ex) when (ex is IOException or Microsoft.Data.Sqlite.SqliteException or UnauthorizedAccessException)
                        {
                            errors[item.Id] = ex.Message;
                        }
                        if (!errors.ContainsKey(item.Id))
                        {
                            if (stop.IsCancellationRequested) break;
                            await server.RunAsync(item.Id, action);
                        }
                    }
                    else if (!ReachedTarget(chat, action))
                        await server.RunAsync(item.Id, action);
                }
                catch (CodexRequestException ex) { errors[item.Id] = ex.Message; }
                catch (Exception ex) when (ex is IOException or InvalidDataException or TimeoutException or System.Text.Json.JsonException)
                {
                    errors[item.Id] = ex.Message;
                    processed++;
                    break;
                }
                progress.Report(++processed);
            }
        }

        // An RPC acknowledgement alone is not proof that the index and log are both in place.
        var after = HistoryStore.Scan(root);
        if (after.IndexReadFailed) throw new IOException("暂时无法核实结果，请按 F5 刷新索引。");
        var observed = after.Chats.ToDictionary(c => c.Id);
        foreach (var item in requests.Take(processed))
        {
            if (deleting)
            {
                if (!review!.Removed(item.Id, observed))
                    errors.TryAdd(item.Id, "仍检测到主索引或归档文件，可能只删除了部分记录，请刷新后核对。");
                continue;
            }
            if (observed.TryGetValue(item.Id, out var chat) && ReachedTarget(chat, action)
                && (action == HistoryAction.Index || InExpectedFolder(root, chat)))
                errors.Remove(item.Id);
            else
                errors.TryAdd(item.Id, "未核实到目标状态，请刷新后重试。");
        }
        return new(after, processed - errors.Count, requests.Count - processed, errors);
    }

    private static bool InExpectedFolder(string root, Chat chat)
    {
        string folder = Path.Combine(root, chat.Archived ? "archived_sessions" : "sessions");
        return chat.File != null && Path.GetFullPath(chat.File).StartsWith(Path.GetFullPath(folder) + Path.DirectorySeparatorChar,
            StringComparison.OrdinalIgnoreCase);
    }
}
