using System.IO;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Shell;

public sealed partial class ShellViewModel
{
    private readonly Dictionary<string, HistoryViewModel> histories = [];
    private HistoryMappingStore HistoryMappings => new(environmentRoot is null ? null : Path.Combine(environmentRoot, "history-mappings.json"));
    private RunViewModel? historicalDisplay;
    public async Task<ManagedCleanupViewModel> CreateManagedCleanupAsync(HistoryEntry entry, CancellationToken ct)
    {
        bool MatchesRun(RunViewModel run) => entry.ManagedBinding is { } binding
            ? HistoryMappings.GetBindings(run.HistoryMapping, run.ManagedHistoryRoots).Contains(binding) && ManagedHistoryIdentity.Matches(binding, entry.RunRoot)
            : Path.GetFullPath(entry.RunRoot).Equals(Path.Combine(Path.GetDirectoryName(run.HistoryMapping.ConfigurationPath)!, "build", "v8-ci", entry.RunId.ToString()), StringComparison.OrdinalIgnoreCase)
                && ResultLinks.UnchangedPhysicalPath(entry.RunRoot);
        if (Documents is not { } documents || EnvironmentSettings is not { } environment || Run is not { } run ||
            entry.Project.Id != SelectedProject?.Id || !MatchesRun(run)) throw new IOException("Не подтверждена связь запуска с проектом.");
        var info = await ManagedCleanupInfo.LoadAsync(entry.RunId, entry.ManagedBinding?.RootId ?? "local", entry.RunRoot, ct, entry.ManagedBinding is null);
        var secrets = await run.GetHistorySecretsAsync();
        if (secrets.Any(secret => secret.Length != 0 && (info.Resources.Any(resource => resource.Path.Contains(secret, StringComparison.Ordinal)) ||
            info.Request.Docker?.Context.Contains(secret, StringComparison.Ordinal) == true || info.Request.Docker?.Endpoint.Contains(secret, StringComparison.Ordinal) == true)))
            throw new IOException("Сведения о ресурсах содержат закрытое значение.");
        return new(info, new ManagedCleanupService(Operations), async (request, token) =>
        {
            if (Documents != documents || EnvironmentSettings != environment || !documents.CanExecute || documents.HostPolicy?.IsTrusted != true ||
                !MatchesRun(run))
                throw new IOException("Настройки или связь запуска изменились.");
            var inherited = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase);
            var values = await environment.CreateSnapshotAsync(inherited, ["v8.cleanup"]);
            var snapshot = new CommandBuilder(run.ExecutablePath).Create(documents.Project, documents, request, values,
                SensitiveValuesCollector.Collect(documents, environment, values).Concat(secrets).Distinct(StringComparer.Ordinal).ToArray());
            return new(snapshot.Id, snapshot.Project, snapshot.Kind, snapshot.Executable, snapshot.Arguments, snapshot.WorkingDirectory,
                snapshot.Environment, snapshot.LockedPaths, snapshot.SensitiveValues, snapshot.FileHashes, snapshot.ConfigurationReady,
                resourceKeys: ["managed-run|" + info.RunRoot.ToUpperInvariant()], dockerEndpoint: request.Docker?.Endpoint, dockerContext: request.Docker?.Context);
        });
    }
    public CleanPreviewViewModel CreateCleanPreview()
    {
        var documents = Documents ?? throw new InvalidOperationException("Выберите проект.");
        var environment = EnvironmentSettings ?? throw new InvalidOperationException("Окружение не выбрано.");
        var executable = Run?.ExecutablePath ?? throw new InvalidOperationException("CLI не выбран.");
        var roots = new List<CleanRoot> { new("", "Все каталоги истории", "scope") };
        roots.AddRange((History?.ManagedRoots ?? []).Select(root => new CleanRoot(root.RootId, root.RootPath, "managed")));
        return new(new CleanService(Operations), async (request, ct) =>
        {
            if (Documents != documents || EnvironmentSettings != environment || !documents.CanExecute || documents.HostPolicy?.IsTrusted != true)
                throw new InvalidOperationException("Сохраните настройки и подтвердите политику хоста.");
            var inherited = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase);
            var values = await environment.CreateSnapshotAsync(inherited);
            return new CommandBuilder(executable).Create(documents.Project, documents, request, values,
                SensitiveValuesCollector.Collect(documents, environment, values));
        }, roots) { SelectedRoot = roots[0] };
    }
    public RunViewModel? RunDisplay => historicalDisplay ?? AllRunModels.FirstOrDefault(model =>
        model.RepositoryPath == RepositoryPath && SelectedOperationId is { } id &&
        model.DisplayOperationId == id) ?? Run;
    public HistoryViewModel? History { get; private set; }
    public async Task<bool> DeleteHistoryRunAsync(HistoryEntry entry, CancellationToken ct)
    {
        if (IsBusy || Documents is not { } documents || EnvironmentSettings is not { } environment || Run is not { } run ||
            History?.Selected != entry || History.CanDeleteSelected != true || History.GetSelectedFolder() is null || !documents.CanExecute || documents.HostPolicy?.IsTrusted != true)
        { Error = "Выберите завершённую сборку без оставшихся ресурсов и сохраните настройки."; return false; }
        var configuration = entry.ConfigurationPath;
        var rootId = entry.ManagedBinding?.RootId ?? "local";
        if (entry.ManagedBinding is { } binding)
        {
            if (!HistoryMappings.GetBindings(run.HistoryMapping, run.ManagedHistoryRoots).Contains(binding) || !ManagedHistoryIdentity.Matches(binding, entry.RunRoot))
            { Error = "Связь истории CI изменилась."; return false; }
        }
        else if (configuration is null || !string.Equals(Path.GetDirectoryName(entry.RunRoot), Path.Combine(Path.GetDirectoryName(configuration)!, "build", "v8-ci"), StringComparison.OrdinalIgnoreCase))
        { Error = "Каталог локальной сборки не подтверждён."; return false; }
        if (entry.ManagedBinding is null && !string.Equals(configuration, documents.ConfigurationPath, StringComparison.OrdinalIgnoreCase))
        { Error = "Выберите конфигурацию, которой принадлежит эта сборка, перед удалением."; return false; }
        IsBusy = true;
        try
        {
            var inherited = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>().ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase);
            var values = await environment.CreateSnapshotAsync(inherited);
            OperationSnapshot Snapshot(bool preview) => new CommandBuilder(run.ExecutablePath).Create(documents.Project, documents,
                new CleanRequest(TimeSpan.FromSeconds(1), entry.ManagedBinding?.RootId, preview, entry.RunId, LocalRun: entry.ManagedBinding is null), values, SensitiveValuesCollector.Collect(documents, environment, values));
            using var service = new CleanService(Operations);
            var preview = await service.PreviewAsync(Snapshot(true), ct);
            bool Exact(CleanPreview report, string outcome) => report.Complete && report.Counters.Failed == 0 && report.Actions.Count == 1 &&
                report.Actions[0].RunId == entry.RunId.ToString() && report.Actions[0].RootId == rootId && report.Actions[0].Outcome == outcome &&
                string.Equals(report.Actions[0].Path, entry.RunRoot, StringComparison.OrdinalIgnoreCase);
            if (!Exact(preview, "would-remove")) { Error = "Сборка не может быть удалена: она активна, изменилась или содержит оставшиеся ресурсы."; return false; }
            var result = await service.DeleteAsync(Snapshot(false), ct);
            if (!Exact(result, "removed")) { Error = "Удаление не подтверждено. Обновите историю."; return false; }
            if (historicalDisplay?.ResultRunId == entry.RunId.ToString()) { historicalDisplay.Dispose(); historicalDisplay = null; Changed(nameof(RunDisplay)); }
            await History.RefreshAsync(ct); Error = null; return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        { Error = error is IOException or InvalidOperationException ? error.Message : "Не удалось удалить сборку: CLI вернул некорректный отчёт."; return false; }
        finally { IsBusy = false; }
    }
    private void BindHistory()
    {
        historicalDisplay?.Dispose(); historicalDisplay = null; Changed(nameof(RunDisplay));
        if (SelectedProject is not { } project) return;
        if (!histories.TryGetValue(project.Id, out var history))
        {
            history = new(project, async () => new HistoryIndex(Operations,
                runModels.Values.Select(model => HistoryMappings.Apply(model.HistoryMapping, model.ManagedHistoryRoots))
                    .Concat(runModels.Values.SelectMany(model => configurationPaths.GetKnown(model.HistoryMapping.Project).Select(path =>
                        new HistoryProjectMapping(model.HistoryMapping.Project, path, [Path.Combine(Path.GetDirectoryName(path)!, "build", "v8-ci")])))).ToArray(),
                await runModels[project.Id].GetHistorySecretsAsync()), HistoryMappings);
            histories.Add(project.Id, history);
        }
        history.SetManagedRoots(runModels[project.Id].HistoryMapping, runModels[project.Id].ManagedHistoryRoots);
        History = history; Changed(nameof(History));
    }
    public async Task<bool> OpenHistoryResultsAsync(HistoryEntry entry, CancellationToken ct)
    {
        if (Documents is null || EnvironmentSettings is null || Run is null || entry.Project.Id != SelectedProject?.Id) return false;
        RunViewModel? display = null;
        try
        {
            if (entry.ManagedBinding is { } binding && (!HistoryMappings.GetBindings(Run.HistoryMapping, Run.ManagedHistoryRoots).Contains(binding) ||
                !ManagedHistoryIdentity.Matches(binding, entry.RunRoot))) throw new IOException("Связь managed истории изменилась.");
            var currentSecrets = await Run.GetHistorySecretsAsync();
            var secrets = entry.OperationId is not null ? Operations.ReadRunSensitiveValues(entry.Project, entry.RunId, entry.RunRoot)
                .Concat(currentSecrets).Distinct(StringComparer.Ordinal).ToArray() : currentSecrets;
            display = new(Documents, EnvironmentSettings, Run.ExecutablePath, operations: Operations, localImages: LocalImages);
            await display.ObserveHistoryAsync(entry, secrets, ct, configurationPaths.GetKnown(entry.Project));
            historicalDisplay?.Dispose(); historicalDisplay = display; Changed(nameof(RunDisplay)); SelectedSection = 0;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { display?.Dispose(); Error = "Не удалось открыть безопасный просмотр результатов."; return false; }
    }
    public void ReturnToHistory()
    { historicalDisplay?.Dispose(); historicalDisplay = null; Changed(nameof(RunDisplay)); SelectedSection = 7; }
    public async Task<bool> RepeatHistoryAsync(HistoryEntry entry, CancellationToken ct)
    {
        if (Documents?.IsDirty == true)
        {
            var choice = await ResolveDirty(Documents, ct);
            if (choice == DirtySwitchChoice.Cancel) return false;
            if (choice == DirtySwitchChoice.Save) { if (!await SaveDocumentsAsync(ct)) return false; }
            else if (!await ReloadDocumentsAsync(ct)) return false;
        }
        if (Run is null || !await Run.PrepareRepeatAsync(entry, ct)) { Error = Run?.Error; return false; }
        historicalDisplay?.Dispose(); historicalDisplay = null; SelectedOperationId = null;
        UpdateBuildSelection(); Changed(nameof(SelectedOperationId)); Changed(nameof(RunDisplay)); SelectedSection = 0;
        return true;
    }
}
