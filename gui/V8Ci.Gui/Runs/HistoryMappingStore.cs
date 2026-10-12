using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Runs;

public sealed record StoredHistoryMapping(string ProjectId, string ConfigurationPath, string RootId, string CiProjectIdentity);

public sealed class HistoryMappingStore(string? path = null)
{
    private readonly string path = Path.GetFullPath(path ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "v8-ci-gui", "history-mappings.json"));
    public IReadOnlyList<ManagedHistoryBinding> GetBindings(HistoryProjectMapping mapping, IReadOnlyList<ManagedHistoryBinding> availableRoots)
        => Read().Where(item => item.ProjectId == mapping.Project.Id && item.ConfigurationPath.Equals(mapping.ConfigurationPath, StringComparison.OrdinalIgnoreCase))
            .Select(item => availableRoots.SingleOrDefault(root => root.RootId == item.RootId) is { } root ? root with { CiProjectIdentity = item.CiProjectIdentity } : null)
            .OfType<ManagedHistoryBinding>().ToArray();
    public HistoryProjectMapping Apply(HistoryProjectMapping mapping, IReadOnlyList<ManagedHistoryBinding> availableRoots)
        => mapping with { ManagedBindings = GetBindings(mapping, availableRoots) };
    public IReadOnlyList<StoredHistoryMapping> GetStored(HistoryProjectMapping mapping)
        => Read().Where(item => item.ProjectId == mapping.Project.Id && item.ConfigurationPath.Equals(mapping.ConfigurationPath, StringComparison.OrdinalIgnoreCase)).ToArray();
    public void RemoveStored(HistoryProjectMapping mapping, StoredHistoryMapping selected)
    {
        if (selected.ProjectId != mapping.Project.Id || !selected.ConfigurationPath.Equals(mapping.ConfigurationPath, StringComparison.OrdinalIgnoreCase)) throw new IOException("Связь принадлежит другому проекту.");
        Write(mapping.Project, values => values.Where(item => item != selected).ToArray());
    }
    public void Save(ProjectIdentity project, string configuration, IReadOnlyList<ManagedHistoryBinding> bindings, IReadOnlySet<string>? availableRootIds = null)
    {
        var additions = bindings.Select(binding => new StoredHistoryMapping(project.Id, Path.GetFullPath(configuration), binding.RootId, binding.CiProjectIdentity)).ToArray();
        foreach (var item in additions) Validate(item);
        Write(project, existing => existing.Where(item => item.ProjectId != project.Id || !item.ConfigurationPath.Equals(configuration, StringComparison.OrdinalIgnoreCase) ||
                availableRootIds is not null && !availableRootIds.Contains(item.RootId)).Concat(additions).Distinct().ToArray());
    }
    private void Write(ProjectIdentity project, Func<StoredHistoryMapping[], StoredHistoryMapping[]> update)
    {
        if (ProjectCatalog.Resolve(project.RepositoryPath) != project) throw new IOException("Каталог проекта изменился.");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        if (!ResultLinks.UnchangedPhysicalPath(Path.GetDirectoryName(path)!)) throw new IOException("Каталог настроек истории изменился.");
        using var lease = new FileStream(path + ".lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
        var values = update(Read());
        if (values.Length > 4096) throw new IOException("Слишком много связей истории.");
        var bytes = JsonSerializer.SerializeToUtf8Bytes(values);
        if (bytes.Length > 1024 * 1024) throw new IOException("Настройки истории слишком большие.");
        var temporary = path + "." + Guid.NewGuid() + ".tmp";
        try
        {
            using (var output = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)) { output.Write(bytes); output.Flush(true); }
            File.Move(temporary, path, true);
        }
        finally { if (File.Exists(temporary)) File.Delete(temporary); }
    }
    private StoredHistoryMapping[] Read()
    {
        if (!File.Exists(path)) return [];
        if (!ResultLinks.UnchangedPhysicalPath(path)) throw new IOException("Файл настроек истории изменился.");
        using var input = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        const int limit = 1024 * 1024;
        if (input.Length > limit) throw new IOException("Настройки истории слишком большие.");
        using var buffer = new MemoryStream(); var block = new byte[8192]; int count;
        while ((count = input.Read(block)) != 0) { if (buffer.Length + count > limit) throw new IOException(); buffer.Write(block, 0, count); }
        try
        {
            using var parsed = JsonDocument.Parse(buffer.ToArray()); StrictJson.RequireUniqueKeys(parsed.RootElement);
            var values = parsed.Deserialize<StoredHistoryMapping[]>() ?? throw new JsonException();
            if (values.Length > 4096 || values.Distinct().Count() != values.Length) throw new JsonException();
            foreach (var item in values) Validate(item);
            return values;
        }
        catch (Exception error) when (error is JsonException or ArgumentException or NullReferenceException)
        { throw new IOException("Не удалось прочитать связи managed истории.", error); }
    }
    private static void Validate(StoredHistoryMapping item)
    {
        if (item is null || item.ProjectId is null || item.ProjectId.Length != 64 || item.ProjectId.Any(character => !Uri.IsHexDigit(character)) ||
            item.ConfigurationPath is null || !Path.IsPathFullyQualified(item.ConfigurationPath) ||
            item.RootId is null || !ManagedHistoryIdentity.SafeComponent(item.RootId) || item.CiProjectIdentity is null || !ManagedHistoryIdentity.ValidProject(item.CiProjectIdentity))
            throw new IOException("Недопустимая связь managed истории.");
    }
}
