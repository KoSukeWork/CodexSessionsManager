using System.ComponentModel;
using System.IO;
using System.Text.Json;
using System.Text.RegularExpressions;
using Microsoft.Data.Sqlite;

namespace CodexHistory;

public sealed class ProjectFolder(string key, string name, int order) : INotifyPropertyChanged
{
    public string Key { get; } = key;
    public string Name { get; } = name;
    public string Label { get; set; } = name;
    public int Order { get; } = order;
    public List<string> Roots { get; } = [];
    public string Description => Roots.Count == 0 ? Name : string.Join("\n", Roots);
    public event PropertyChangedEventHandler? PropertyChanged;
    public bool Expanded
    {
        get;
        set
        {
            if (field == value) return;
            field = value;
            PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(nameof(Expanded)));
        }
    }
}

internal sealed class ProjectCatalog
{
    private readonly Dictionary<string, ProjectFolder> projects = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProjectFolder> roots = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, ProjectFolder> folders = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<Guid, ProjectFolder> assignments = [];
    private readonly HashSet<Guid> projectless = [];
    private readonly ProjectFolder loose = new("unassigned", "未归入项目", int.MaxValue);
    private readonly string userFolder = Normalize(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile));
    private static readonly Regex Generated = new(@"\\Documents\\Codex\\\d{4}-\d{2}-\d{2}(\\|$)", RegexOptions.IgnoreCase);

    private static string Normalize(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return "";
        string value = path.Replace('/', '\\');
        if (value.StartsWith(@"\\?\UNC\", StringComparison.OrdinalIgnoreCase)) value = @"\\" + value[8..];
        else if (value.StartsWith(@"\\?\")) value = value[4..];
        try
        {
            if (Path.IsPathFullyQualified(value)) value = Path.GetFullPath(value);
        }
        catch (Exception ex) when (ex is ArgumentException or IOException or NotSupportedException) { }
        return Path.TrimEndingDirectorySeparator(value);
    }

    private void AddRoot(ProjectFolder project, string path)
    {
        string normalized = Normalize(path);
        if (normalized.Length == 0) return;
        if (!project.Roots.Contains(normalized, StringComparer.OrdinalIgnoreCase)) project.Roots.Add(normalized);
        roots.TryAdd(normalized, project);
    }

    public void LoadProjects(SqliteConnection db)
    {
        using var query = db.CreateCommand();
        query.CommandText = "SELECT count(*) FROM sqlite_master WHERE type='table' AND name IN ('projects', 'project_roots')";
        if (Convert.ToInt32(query.ExecuteScalar()) != 2) return;
        query.CommandText = """
            SELECT p.id, coalesce(p.name,''), coalesce(r.path,'')
            FROM projects p LEFT JOIN project_roots r ON p.id = r.project_id
            ORDER BY p.position, p.id, r.position
            """;
        using var rows = query.ExecuteReader();
        while (rows.Read())
        {
            var id = rows.GetString(0);
            var path = rows.GetString(2);
            if (!projects.TryGetValue(id, out var project))
            {
                string name = rows.GetString(1).Trim();
                if (name.Length == 0) name = Path.GetFileName(Normalize(path));
                project = new ProjectFolder(id, name.Length == 0 ? "未命名项目" : name, projects.Count);
                projects[id] = project;
            }
            AddRoot(project, path);
        }
    }

    // Older desktop versions stored assignments separately and used different IDs for the same roots.
    public void LoadDesktopAssignments(string home)
    {
        var path = Path.Combine(home, ".codex-global-state.json");
        if (!File.Exists(path)) return;
        using var stream = File.Open(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var state = JsonDocument.Parse(stream);
        var config = state.RootElement;
        if (config.ValueKind != JsonValueKind.Object) return;
        if (config.TryGetProperty("local-projects", out var local) && local.ValueKind == JsonValueKind.Object)
        {
            foreach (var entry in local.EnumerateObject())
            {
                if (entry.Value.ValueKind != JsonValueKind.Object ||
                    !entry.Value.TryGetProperty("rootPaths", out var paths) || paths.ValueKind != JsonValueKind.Array)
                    continue;
                var directories = paths.EnumerateArray().Where(p => p.ValueKind == JsonValueKind.String)
                    .Select(p => Normalize(p.GetString()!)).Where(p => p.Length > 0).ToList();
                if (directories.Count == 0) continue;
                var mapped = directories.Select(p => roots.GetValueOrDefault(p)).FirstOrDefault(p => p != null);
                if (mapped == null)
                {
                    var name = entry.Value.StringValue("name");
                    if (name.Length == 0) name = Path.GetFileName(directories[0]);
                    mapped = new ProjectFolder(entry.Name, name, projects.Count);
                    foreach (var directory in directories) AddRoot(mapped, directory);
                }
                projects.TryAdd(entry.Name, mapped);
            }
        }
        if (config.TryGetProperty("thread-project-assignments", out var entries) && entries.ValueKind == JsonValueKind.Object)
        {
            foreach (var item in entries.EnumerateObject())
            {
                if (Guid.TryParse(item.Name, out var id) &&
                    projects.TryGetValue(item.Value.StringValue("projectId"), out var project))
                    assignments[id] = project;
            }
        }
        if (config.TryGetProperty("projectless-thread-ids", out var free) && free.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in free.EnumerateArray())
                if (item.ValueKind == JsonValueKind.String && Guid.TryParse(item.GetString(), out var id)) projectless.Add(id);
        }
    }

    public ProjectFolder Resolve(Guid id, string? projectId, string directory)
    {
        if (projectId != null && projects.TryGetValue(projectId, out var project)) return project;
        if (assignments.TryGetValue(id, out var manual)) return manual;
        if (projectless.Contains(id)) return loose;
        string path = Normalize(directory);
        if (path.Length == 0) return loose;
        // Walk whole path components, starting at the deepest nested project.
        for (string? current = path; !string.IsNullOrEmpty(current); current = Path.GetDirectoryName(current))
            if (roots.TryGetValue(current, out var folder)) return folder;
        if (path.Equals(userFolder, StringComparison.OrdinalIgnoreCase) || Generated.IsMatch(path)
            || Path.GetFileName(path).Length == 0) return loose;
        if (folders.TryGetValue(path, out var earlier)) return earlier;
        var local = new ProjectFolder(path, Path.GetFileName(path), int.MaxValue - 1);
        local.Roots.Add(path);
        folders[path] = local;
        return local;
    }

    public static void DistinguishNames(IEnumerable<Chat> chats)
    {
        var groups = chats.Select(c => c.Project).Distinct().GroupBy(p => p.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var duplicates in groups.Where(g => g.Count() > 1))
        {
            foreach (var folder in duplicates)
            {
                string? parent = Path.GetDirectoryName(folder.Roots.FirstOrDefault());
                if (string.IsNullOrEmpty(parent)) continue;
                string suffix = Path.GetFileName(parent);
                if (suffix.Length == 0 || duplicates.Any(other => other != folder && string.Equals(suffix,
                    Path.GetFileName(Path.GetDirectoryName(other.Roots.FirstOrDefault())), StringComparison.OrdinalIgnoreCase)))
                    suffix = parent;
                folder.Label = $"{folder.Name}  ·  {suffix}";
            }
        }
    }
}
