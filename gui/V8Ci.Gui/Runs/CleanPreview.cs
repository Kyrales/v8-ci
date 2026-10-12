using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Runs;

public sealed record CleanRoot(string RootId, string Path, string Kind);
public sealed record CleanAction(string RunId, string RootId, string Path, string Outcome, ulong? SizeBytes)
{
    [JsonIgnore] public string OutcomeLabel => Outcome == "removed" ? "Удалено" : "К удалению";
}
public sealed record CleanDiagnostic(string Path, string Operation);
public sealed record CleanCounters(ulong Examined, ulong Deleted, ulong Skipped, ulong Failed, ulong? CandidateSizeBytes, ulong? DeletedSizeBytes);

public sealed record CleanPreview(int Protocol, string Command, bool DryRun, double OlderThanSeconds, bool Complete,
    IReadOnlyList<CleanRoot> Roots, IReadOnlyList<CleanAction> Actions, CleanCounters Counters, IReadOnlyList<CleanDiagnostic> Diagnostics)
{
    [JsonIgnore] public bool CanDelete => DryRun && Complete && Counters.Failed == 0 && Diagnostics.Count == 0;
    public static CleanPreview Parse(string json)
    {
        if (json.Length > 4 * 1024 * 1024) throw new IOException("Отчёт очистки слишком большой.");
        using var document = JsonDocument.Parse(json);
        StrictJson.RequireUniqueKeys(document.RootElement);
        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower, RespectRequiredConstructorParameters = true };
        var result = JsonSerializer.Deserialize<CleanPreview>(json, options) ?? throw new JsonException();
        static string Normalize(string path) => Path.IsPathFullyQualified(path)
            ? ProjectCatalog.NormalizeAbsolutePath(path) : throw new JsonException("В отчёте очистки нужен абсолютный путь.");
        if (result.Roots is not null && result.Actions is not null)
            result = result with {
                Roots = result.Roots.Select(root => root is null ? root! : root with { Path = Normalize(root.Path) }).ToArray(),
                Actions = result.Actions.Select(action => action is null ? action! : action with { Path = Normalize(action.Path) }).ToArray()
            };
        if (result.Protocol != 1 || result.Command != "clean" || !double.IsFinite(result.OlderThanSeconds) || result.OlderThanSeconds <= 0 ||
            result.Roots is null || result.Actions is null || result.Counters is null || result.Diagnostics is null ||
            result.Roots.Count > 4096 || result.Actions.Count > 100000 || result.Diagnostics.Count > 100000 ||
            result.Roots.Any(root => root is null || string.IsNullOrEmpty(root.RootId) || !Path.IsPathFullyQualified(root.Path) || root.Kind is not ("local" or "managed")) ||
            result.Roots.Select(root => root.RootId).Distinct(StringComparer.Ordinal).Count() != result.Roots.Count ||
            result.DryRun && result.Counters.Deleted != 0 || !result.DryRun && result.Counters.Deleted != (ulong)result.Actions.Count ||
            result.Actions.Any(action => action is null || !Guid.TryParse(action.RunId, out var id) || id == Guid.Empty ||
                !result.Roots.Any(root => root.RootId == action.RootId) || !Path.IsPathFullyQualified(action.Path) ||
                !result.Roots.Any(root => root.RootId == action.RootId && Path.GetFullPath(action.Path).StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root.Path)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase)) ||
                Path.GetFileName(action.Path) != action.RunId ||
                action.Outcome != (result.DryRun ? "would-remove" : "removed")) ||
            result.Diagnostics.Any(item => item is null || string.IsNullOrEmpty(item.Path) || string.IsNullOrEmpty(item.Operation)))
            throw new JsonException("Неподдерживаемый отчёт очистки CLI.");
        return result;
    }
}
