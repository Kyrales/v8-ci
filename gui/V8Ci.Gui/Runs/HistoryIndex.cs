using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Runs;

public sealed record ManagedHistoryBinding(string RootId, string RootPath, string CiProjectIdentity);
public sealed record HistoryProjectMapping(ProjectIdentity Project, string ConfigurationPath, IReadOnlyList<string> RunRoots)
{
    public IReadOnlyList<ManagedHistoryBinding> ManagedBindings { get; init; } = [];
}
public sealed record HistoryEntry(Guid RunId, string RunRoot, ProjectIdentity Project, string? ConfigurationPath,
    string? Pipeline, string? Profile, DateTimeOffset? StartedAt, long? DurationMs, RunObservation Observation, Guid? OperationId)
{
    public string? AllureUrl { get; init; }
    public string? AllureStatus { get; init; }
    public ManagedHistoryBinding? ManagedBinding { get; init; }
    public string PipelineLabel => Pipeline ?? "Неизвестен";
    public string ProfileLabel => Profile ?? "Неизвестен";
    public string StartedLabel => StartedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "Дата неизвестна";
    public string DurationLabel => DurationMs is { } value ? TimeSpan.FromMilliseconds(value).ToString(@"hh\:mm\:ss") : "Нет данных";
    public string StatusLabel => Observation.State == "terminal" ? Observation.TerminalExit switch
        { "success" => "Успешно", "test" => "Тесты не пройдены", "config" or "infra" => "Ошибка", "cancelled" => "Отменено", _ => "Неизвестно" } :
        Observation.State is "running" or "cleanup-pending" or "terminalizing" ? "В работе" : "Неизвестно";
}

public sealed class HistoryIndex(OperationRegistry? operations = null, IReadOnlyList<HistoryProjectMapping>? mappings = null, IReadOnlyList<string>? sensitiveValues = null)
{
    public IReadOnlyList<string> Diagnostics { get; private set; } = [];
    public async Task<IReadOnlyList<HistoryEntry>> LoadAsync(ProjectIdentity project, CancellationToken ct)
    {
        if (ProjectCatalog.Resolve(project.RepositoryPath) != project) throw new IOException("Каталог проекта изменился.");
        operations?.Refresh();
        var records = operations?.Records ?? [];
        var owners = (mappings ?? []).ToList();
        foreach (var candidate in records.Select(record => record.Project).Append(project).DistinctBy(item => item.Id))
            if (!owners.Any(owner => owner.Project.Id == candidate.Id))
                owners.Add(new(candidate, Path.Combine(candidate.RepositoryPath, "v8ci.yaml"), [Path.Combine(candidate.RepositoryPath, "build", "v8-ci")]));
        var errors = new List<string>(); var discovered = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var visited = 0;
        void Scan(string path, int depth)
        {
            ct.ThrowIfCancellationRequested();
            if (!Directory.Exists(path)) return;
            if (++visited > 4096) throw new IOException("История содержит слишком много каталогов. Уточните область просмотра.");
            if (!ResultLinks.UnchangedPhysicalPath(path)) throw new IOException("Каталог истории содержит перенаправление.");
            if (Guid.TryParseExact(Path.GetFileName(path), "D", out _) && File.Exists(Path.Combine(path, "run.json"))) { discovered.Add(path); return; }
            if (depth == 0) return;
            foreach (var child in Directory.EnumerateDirectories(path)) Scan(child, depth - 1);
        }
        foreach (var root in owners.Where(owner => owner.Project.Id == project.Id).SelectMany(owner => owner.RunRoots.Concat(owner.ManagedBindings.Select(binding => binding.RootPath))).Distinct(StringComparer.OrdinalIgnoreCase))
            try { Scan(Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)), 3); }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException) { errors.Add(error.Message); }
        foreach (var record in records.Where(record => record.Project.Id == project.Id && record.RunId is not null && record.RunRoot is not null))
            try
            {
                var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(record.RunRoot!));
                if (!Path.GetFileName(root).Equals(record.RunId!.Value.ToString(), StringComparison.OrdinalIgnoreCase))
                    throw new IOException("Идентификатор каталога истории не совпадает с записью GUI.");
                Scan(root, 0);
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { errors.Add(error.Message); }
        var entries = new List<HistoryEntry>(); var reader = new RunReader();
        foreach (var root in discovered)
        {
            ct.ThrowIfCancellationRequested();
            var matchingRecords = records.Where(record => record.RunRoot?.Equals(root, StringComparison.OrdinalIgnoreCase) == true).ToArray();
            if (matchingRecords.Select(record => record.Project.Id).Distinct().Count() > 1) { errors.Add("Неоднозначный проект запуска: " + Path.GetFileName(root)); continue; }
            var origins = matchingRecords.Where(record => record.Kind == OperationKind.Run).ToArray();
            if (origins.Length > 1 || matchingRecords.Any(record => record.RunId != Guid.Parse(Path.GetFileName(root))))
            { errors.Add("Неоднозначное происхождение запуска: " + Path.GetFileName(root)); continue; }
            var record = origins.SingleOrDefault() ?? matchingRecords.LastOrDefault();
            var possible = owners.Where(owner => record is not null
                ? owner.RunRoots.Concat(owner.ManagedBindings.Select(binding => binding.RootPath)).Any(parent => root.StartsWith(Path.TrimEndingDirectorySeparator(Path.GetFullPath(parent)) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                : IsLocalRoot(owner, root) || owner.ManagedBindings.Any(binding => ManagedHistoryIdentity.Matches(binding, root)))
                .DistinctBy(owner => owner.Project.Id).ToArray();
            if (record is null && possible.Length != 1) { errors.Add("Неоднозначный проект запуска: " + Path.GetFileName(root)); continue; }
            var ownerId = record?.Project.Id ?? possible[0].Project.Id;
            if (ownerId != project.Id) continue;
            var mapping = possible.FirstOrDefault(owner => owner.Project.Id == ownerId);
            try
            {
                var observation = await reader.ReadAsync(root, ct).ConfigureAwait(false);
                if (observation.IsStale) { errors.Add("Не удалось прочитать запуск: " + Path.GetFileName(root)); continue; }
                var file = Path.Combine(root, "run.json");
                if (!ResultLinks.UnchangedPhysicalPath(file)) throw new IOException("Файл истории содержит перенаправление.");
                await using var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
                if (stream.Length > 4 * 1024 * 1024) throw new IOException("Файл истории слишком большой.");
                using var buffer = new MemoryStream(); var bytes = new byte[8192]; int count;
                while ((count = await stream.ReadAsync(bytes, ct).ConfigureAwait(false)) != 0)
                { if (buffer.Length + count > 4 * 1024 * 1024) throw new IOException("Файл истории слишком большой."); buffer.Write(bytes, 0, count); }
                using var parsed = JsonDocument.Parse(new UTF8Encoding(false, true).GetString(buffer.ToArray()));
                StrictJson.RequireUniqueKeys(parsed.RootElement); var run = parsed.RootElement;
                if (run.GetProperty("version").GetUInt64() != observation.Generation) throw new IOException("Запуск изменился во время чтения истории.");
                DateTimeOffset? started = run.TryGetProperty("started_unix_ms", out var stamp) && stamp.TryGetInt64(out var milliseconds) && milliseconds > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(milliseconds) : null;
                long? duration = run.TryGetProperty("duration_ms", out var elapsed) && elapsed.TryGetInt64(out var value) && value >= 0 ? value : null;
                var profile = run.TryGetProperty("profile", out var selected) && selected.ValueKind == JsonValueKind.String ? selected.GetString() : null;
                if (profile?.Length > 256 || profile?.Any(char.IsControl) == true) profile = null;
                var pipeline = record?.Kind == OperationKind.Run && !string.IsNullOrWhiteSpace(record.Pipeline) ? record.Pipeline : null;
                var secrets = (record is null ? Array.Empty<string>() : operations!.ReadRunSensitiveValues(project, Guid.Parse(Path.GetFileName(root)), root)).Concat(sensitiveValues ?? []).ToArray();
                foreach (var secret in secrets.SelectMany(value => new[] { value }.Concat(value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries)))
                    .Where(value => value.Length != 0).Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length))
                { profile = profile?.Replace(secret, "[скрыто]", StringComparison.Ordinal); pipeline = pipeline?.Replace(secret, "[скрыто]", StringComparison.Ordinal); }
                var publication = await new ReportPublicationReader().ReadAsync(observation, secrets, ct).ConfigureAwait(false);
                var savedUrl = matchingRecords.LastOrDefault(item => item.AllureUrl is not null)?.AllureUrl;
                entries.Add(new HistoryEntry(Guid.Parse(Path.GetFileName(root)), root, project, record?.ConfigurationPath ?? mapping?.ConfigurationPath, pipeline, profile, started, duration, observation, record?.Id)
                    { AllureUrl = publication.HasEvidence ? publication.Url?.AbsoluteUri : savedUrl is null ? null : new ResultLinks().ResolveAllure(savedUrl, secrets)?.AbsoluteUri,
                      AllureStatus = publication.HasEvidence ? publication.Status : null,
                      ManagedBinding = mapping?.ManagedBindings.FirstOrDefault(binding => ManagedHistoryIdentity.Matches(binding, root)) });
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or KeyNotFoundException or ArgumentException or DecoderFallbackException)
            { errors.Add("Не удалось прочитать запуск: " + Path.GetFileName(root)); }
        }
        Diagnostics = errors.Take(100).ToArray();
        return entries.OrderByDescending(entry => entry.StartedAt).ThenByDescending(entry => entry.RunId).ToArray();
    }
    private static bool IsLocalRoot(HistoryProjectMapping owner, string runRoot)
    {
        var local = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(owner.ConfigurationPath))!, "build", "v8-ci");
        return owner.RunRoots.Any(root => Path.TrimEndingDirectorySeparator(Path.GetFullPath(root)).Equals(local, StringComparison.OrdinalIgnoreCase)) &&
            Path.GetDirectoryName(runRoot)?.Equals(local, StringComparison.OrdinalIgnoreCase) == true;
    }
}
