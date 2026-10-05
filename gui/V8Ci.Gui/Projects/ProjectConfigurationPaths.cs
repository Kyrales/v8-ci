using System.IO;
using System.Text.Json;

namespace V8Ci.Gui.Projects;

internal sealed class ProjectConfigurationPaths(string? preferencesRoot)
{
    private readonly string root = Path.Combine(preferencesRoot ?? Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui"), "configuration-paths");

    private string PreferencePath(ProjectIdentity project) => Path.Combine(root,
        Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(project.Id))) + ".json");

    private sealed record Selection(string Current, string[] History);
    private Selection Read(ProjectIdentity project)
    {
        var file = PreferencePath(project);
        var defaultPath = Path.Combine(project.RepositoryPath, "v8ci.yaml");
        if (!File.Exists(file)) return new(defaultPath, [defaultPath]);
        using var json = JsonDocument.Parse(File.ReadAllText(file));
        V8Ci.Gui.Execution.StrictJson.RequireUniqueKeys(json.RootElement);
        var stored = json.RootElement.ValueKind == JsonValueKind.String
            ? new Selection(json.RootElement.GetString()!, [defaultPath, json.RootElement.GetString()!])
            : json.Deserialize<Selection>() ?? throw new IOException("Не удалось прочитать путь конфигурации.");
        if (stored.Current is null || stored.History is null || stored.History.Length > 256 ||
            !Path.IsPathFullyQualified(stored.Current) || stored.History.Any(path => path is null || !Path.IsPathFullyQualified(path)))
            throw new IOException("Недопустимые пути конфигураций проекта.");
        return stored;
    }
    public string Get(ProjectIdentity project) => Path.GetFullPath(Read(project).Current);
    public IReadOnlyList<string> GetKnown(ProjectIdentity project) => Read(project).History.Select(Path.GetFullPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();

    public void Set(ProjectIdentity project, string configurationPath)
    {
        var previous = Read(project);
        var current = Path.GetFullPath(configurationPath);
        var history = previous.History.Append(previous.Current).Append(current).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (history.Length > 256) throw new IOException("Слишком много конфигураций проекта.");
        Directory.CreateDirectory(root);
        var file = PreferencePath(project);
        var temporary = file + "." + Guid.NewGuid() + ".tmp";
        try
        {
            File.WriteAllText(temporary, JsonSerializer.Serialize(new Selection(current, history)));
            File.Move(temporary, file, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
}
