using System.Buffers;
using System.IO;
using System.Text.Json;
using ZstdSharp;

namespace CodexHistory;

public sealed record Message(string Role, string Text, string Time)
{
    public bool FromUser => Role == "你";
}

public sealed record Reading(List<Message> Messages, int Skipped);
public sealed record Header(string Directory, string Provider, bool IsAgent, DateTime Started, string FirstMessage);

public static class Transcript
{
    public static string StringValue(this JsonElement obj, string field) =>
        obj.ValueKind == JsonValueKind.Object && obj.TryGetProperty(field, out var value) &&
        value.ValueKind == JsonValueKind.String ? value.GetString() ?? "" : "";

    public static bool IsFileError(Exception error) =>
        error is IOException or InvalidDataException or UnauthorizedAccessException or JsonException or ZstdException;

    // Only buffer a line at a time. Tool output and embedded images can be very large.
    private static IEnumerable<ReadOnlyMemory<byte>> Lines(string file, CancellationToken token)
    {
        using var input = File.Open(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var decoder = file.EndsWith(".zst", StringComparison.OrdinalIgnoreCase) ? new DecompressionStream(input) : null;
        Stream stream = decoder is null ? input : decoder;
        byte[] buffer = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            var line = new ArrayBufferWriter<byte>();
            const int maxSize = 16 * 1024 * 1024;
            bool oversized = false;
            int count;
            while ((count = stream.Read(buffer, 0, buffer.Length)) > 0)
            {
                token.ThrowIfCancellationRequested();
                int offset = 0;
                while (offset < count)
                {
                    int end = Array.IndexOf(buffer, (byte)'\n', offset, count - offset);
                    int length = (end >= 0 ? end : count) - offset;
                    if (line.WrittenCount + length > maxSize) oversized = true;
                    if (!oversized) line.Write(buffer.AsSpan(offset, length));
                    if (end < 0) break;
                    if (oversized) yield return ReadOnlyMemory<byte>.Empty;
                    else if (line.WrittenCount > 0) yield return line.WrittenMemory;
                    line.ResetWrittenCount();
                    oversized = false;
                    offset = end + 1;
                }
            }
            if (oversized) yield return ReadOnlyMemory<byte>.Empty;
            else if (line.WrittenCount > 0) yield return line.WrittenMemory;
        }
        finally { ArrayPool<byte>.Shared.Return(buffer); }
    }

    private static DateTime Timestamp(JsonElement entry) =>
        DateTimeOffset.TryParse(entry.StringValue("timestamp"), out var stamp) ? stamp.LocalDateTime : DateTime.MinValue;

    public static Header ReadHeader(string file, bool needTitle)
    {
        var header = new Header("", "", false, DateTime.MinValue, "");
        int inspected = 0;
        foreach (var line in Lines(file, CancellationToken.None))
        {
            if ((inspected += line.Length) > 4 * 1024 * 1024) break;
            if (line.IsEmpty) continue;
            using var doc = JsonDocument.Parse(line);
            var root = doc.RootElement;
            if (!root.TryGetProperty("payload", out var data) || data.ValueKind != JsonValueKind.Object) continue;
            if (root.StringValue("type") == "session_meta")
            {
                bool agent = data.TryGetProperty("source", out var source) &&
                    source.ValueKind == JsonValueKind.Object && source.TryGetProperty("subagent", out _);
                header = new(data.StringValue("cwd"), data.StringValue("model_provider"), agent, Timestamp(data), "");
                if (!needTitle || agent) return header;
            }
            else if (ParseMessage(root) is { FromUser: true } user)
                return header with { FirstMessage = user.Text };
        }
        return header;
    }

    private static bool IsEnvironment(string text) =>
        text.StartsWith("# AGENTS.md instructions", StringComparison.OrdinalIgnoreCase) ||
        text.StartsWith("<environment_context>") || text.StartsWith("<permissions instructions>") ||
        text.StartsWith("<turn_aborted>") || text.StartsWith("<subagent_notification>") ||
        text.StartsWith("<collaboration_mode>") || text.StartsWith("<app-context>") ||
        text.StartsWith("<user_instructions>") || text.StartsWith("<skill>") ||
        text.StartsWith("<INSTRUCTIONS>") || text.StartsWith("<local-command-");

    private static Message? ParseMessage(JsonElement root)
    {
        if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("payload", out var data)) return null;
        var kind = root.StringValue("type");
        var item = data.StringValue("type");
        string text;
        string role;
        if (kind == "response_item" && item == "message")
        {
            var actor = data.StringValue("role");
            if (actor is not ("user" or "assistant") ||
                !data.TryGetProperty("content", out var content) || content.ValueKind != JsonValueKind.Array)
                return null;
            var parts = new List<string>();
            foreach (var part in content.EnumerateArray())
            {
                var type = part.StringValue("type");
                if (type is "input_image" or "output_image") parts.Add("〔图片〕");
                if (type is not ("input_text" or "output_text" or "text")) continue;
                var body = part.StringValue("text").Trim();
                if (actor == "user" && IsEnvironment(body)) continue;
                if (body.Length > 0) parts.Add(body);
            }
            text = string.Join("\n", parts);
            role = actor == "user" ? "你" : data.StringValue("phase") == "commentary" ? "Codex · 进度" : "Codex";
        }
        else if (kind == "event_msg" && item is "user_message" or "agent_message")
        {
            role = item == "user_message" ? "你" : "Codex";
            text = data.StringValue("message").Trim();
            if (role == "你" && IsEnvironment(text)) return null;
        }
        else return null;
        if (text.Length == 0) return null;
        DateTime stamp = Timestamp(root);
        return new(role, text, stamp == DateTime.MinValue ? "" : stamp.ToString("MM-dd  HH:mm"));
    }

    public static Reading Read(string file, CancellationToken token)
    {
        var messages = new List<Message>();
        var oldEvents = new List<Message>();
        int skipped = 0;
        try
        {
            foreach (var line in Lines(file, token))
            {
                if (line.IsEmpty) { skipped++; continue; }
                var prefix = line.Span[..Math.Min(line.Length, 600)];
                if (prefix.IndexOf("\"message\""u8) < 0 && prefix.IndexOf("\"user_message\""u8) < 0
                    && prefix.IndexOf("\"agent_message\""u8) < 0) continue;
                try
                {
                    using var doc = JsonDocument.Parse(line);
                    var root = doc.RootElement;
                    var message = ParseMessage(root);
                    if (message == null) continue;
                    if (root.StringValue("type") == "response_item") messages.Add(message);
                    else oldEvents.Add(message);
                }
                catch (JsonException) { skipped++; }
            }
        }
        catch (Exception ex) when (IsFileError(ex) && messages.Count + oldEvents.Count > 0) { skipped++; }
        return new(messages.Count > 0 ? messages : oldEvents, skipped);
    }
}
