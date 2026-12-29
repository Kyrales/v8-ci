using System.Collections.ObjectModel;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed record StageSelectionCatalog(string Fingerprint, IReadOnlyList<PlannedStage> Stages)
{
    public static StageSelectionCatalog Parse(string text, IReadOnlyList<string>? secrets = null)
    {
        using var json = JsonDocument.Parse(text); StrictJson.RequireUniqueKeys(json.RootElement);
        var catalog = json.RootElement.GetProperty("selection_catalog");
        var fingerprint = catalog.GetProperty("fingerprint").GetString();
        if (fingerprint is null || !Regex.IsMatch(fingerprint, "\\A[a-f0-9]{64}\\z", RegexOptions.CultureInvariant)) throw new JsonException("Некорректный отпечаток каталога.");
        // The catalog remains the full graph even when executable nodes are a subset.
        var descriptors = catalog.GetProperty("nodes").EnumerateArray().Select(node => new {
            id = node.GetProperty("id"), ordinal = node.GetProperty("ordinal"), step = node.GetProperty("step"),
            va_group = node.TryGetProperty("va_group", out var group) ? group : default,
            database_reference = node.TryGetProperty("database_reference", out var reference) ? reference : (JsonElement?)null,
            dependencies = node.GetProperty("edges").EnumerateArray().Select(edge => edge.GetProperty("dependency")).ToArray()
        }).ToArray();
        var stages = CliPlan.Parse(JsonSerializer.Serialize(new { nodes = descriptors }));
        var required = catalog.GetProperty("nodes").EnumerateArray().ToDictionary(node => node.GetProperty("id").GetString()!, node =>
            node.GetProperty("required_ids").EnumerateArray().Select(id => id.GetString() ?? throw new JsonException()).ToArray(), StringComparer.Ordinal);
        var ids = stages.Where(stage => !stage.IsVaBarrier).Select(stage => stage.Id).ToHashSet(StringComparer.Ordinal);
        if (required.Values.SelectMany(value => value).Any(id => !ids.Contains(id))) throw new JsonException("Неизвестная зависимость выбора.");
        var mask = new StageIdentityMask(stages.Select(stage => stage.Id), secrets ?? []);
        return new(fingerprint, Array.AsReadOnly(stages.Select(stage =>
            mask.Stage(stage with { RequiredIds = Array.AsReadOnly(required[stage.Id]) })).ToArray()));
    }
}

public sealed record StageSelectionSnapshot
{
    public string Mode { get; }
    public IReadOnlyList<string> Ids { get; }
    public string CatalogFingerprint { get; }
    public StageSelectionSnapshot(string mode, IEnumerable<string> ids, string catalogFingerprint)
    {
        if (mode is not ("full" or "subset")) throw new ArgumentException("Неизвестный режим выбора.");
        Mode = mode; Ids = Array.AsReadOnly(ids.Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray()); CatalogFingerprint = catalogFingerprint;
    }
    public bool Matches(StageSelectionSnapshot? other) => other is not null && Mode == other.Mode && CatalogFingerprint == other.CatalogFingerprint && Ids.SequenceEqual(other.Ids, StringComparer.Ordinal);
}

public sealed class StageSelectionState
{
    private readonly Dictionary<string, PlannedStage> stages;
    private readonly HashSet<string> selected = new(StringComparer.Ordinal);
    public StageSelectionCatalog Catalog { get; }
    public event EventHandler? Changed;
    public StageSelectionState(StageSelectionCatalog catalog)
    { Catalog = catalog; stages = catalog.Stages.ToDictionary(stage => stage.Id, StringComparer.Ordinal); SelectAll(); }
    public IReadOnlyList<string> SelectedIds => Array.AsReadOnly(selected.Order(StringComparer.Ordinal).ToArray());
    internal IReadOnlyList<string> SelectedSourceIds => Array.AsReadOnly(selected.Select(id => stages[id].SourceId)
        .Order(StringComparer.Ordinal).ToArray());
    public bool IsChecked(string id) => selected.Contains(id);
    public string? ValidationError
    {
        get
        {
            if (selected.Count == 0) return "Выберите хотя бы один этап.";
            foreach (var id in selected.Order(StringComparer.Ordinal))
                foreach (var required in stages[id].RequiredIds)
                    if (!selected.Contains(required)) return $"Для этапа «{stages[id].Name}» необходим этап «{stages[required].Name}» ({required}).";
            if (selected.Any(id => (stages[id].Kind ?? id) == "report.publish") &&
                !selected.Any(id => (stages[id].Kind ?? id) is "v8.syntax" or "v8.test.yaxunit" or "v8.test.va" ||
                    stages[id].VaGroupIndex is not null))
                return "Для отчёта выберите хотя бы одну проверку.";
            return null;
        }
    }
    public void SelectAll() { selected.Clear(); selected.UnionWith(stages.Values.Where(stage => !stage.IsVaBarrier).Select(stage => stage.Id)); Changed?.Invoke(this, EventArgs.Empty); }
    public void Clear() { selected.Clear(); Changed?.Invoke(this, EventArgs.Empty); }
    public void RestoreExact(IEnumerable<string> ids)
    {
        var sourceStages = stages.Values.Where(stage => !stage.IsVaBarrier).ToDictionary(stage => stage.SourceId, StringComparer.Ordinal);
        var restored = ids.Select(id => sourceStages.TryGetValue(id, out var stage) ? stage.Id
            : throw new ArgumentException("Выбор содержит неизвестный этап.")).ToArray();
        selected.Clear(); selected.UnionWith(restored); Changed?.Invoke(this, EventArgs.Empty);
    }
    public void SetChecked(string id, bool value)
    {
        if (!stages.TryGetValue(id, out var stage) || stage.IsVaBarrier) throw new ArgumentException("Этап недоступен для выбора.");
        if (value) { selected.Add(id); selected.UnionWith(stage.RequiredIds); } else selected.Remove(id);
        Changed?.Invoke(this, EventArgs.Empty);
    }
    private PlannedStage[] VaGroups(string blockId)
    {
        if (blockId == "v8.test.va")
            return stages.Values.Where(stage => stage.VaGroupIndex is not null).ToArray();
        if (stages.TryGetValue(blockId, out var block) && block.IsVaBarrier)
            return block.PredecessorIds.Where(stages.ContainsKey).Select(id => stages[id]).Where(stage => stage.VaGroupIndex is not null).ToArray();
        throw new ArgumentException("Неизвестный блок VA.");
    }
    public bool? GetVaSelection(string blockId)
    { var groups = VaGroups(blockId); var count = groups.Count(group => selected.Contains(group.Id)); return count == 0 ? false : count == groups.Length ? true : null; }
    public void SetVaChecked(string blockId, bool value)
    {
        foreach (var group in VaGroups(blockId)) { if (value) { selected.Add(group.Id); selected.UnionWith(group.RequiredIds); } else selected.Remove(group.Id); }
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
