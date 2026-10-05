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
        if (Documents is not { } documents || EnvironmentSettings is not { } environment || Run is not { } run ||
            entry.Project.Id != SelectedProject?.Id || entry.ManagedBinding is not { } binding ||
            !HistoryMappings.GetBindings(run.HistoryMapping, run.ManagedHistoryRoots).Contains(binding) ||
            !ManagedHistoryIdentity.Matches(binding, entry.RunRoot)) throw new IOException("Не подтверждена связь managed запуска с проектом.");
        var info = await ManagedCleanupInfo.LoadAsync(entry.RunId, binding.RootId, entry.RunRoot, ct);
        var secrets = await run.GetHistorySecretsAsync();
        if (secrets.Any(secret => secret.Length != 0 && (info.Resources.Any(resource => resource.Path.Contains(secret, StringComparison.Ordinal)) ||
            info.Request.Docker?.Context.Contains(secret, StringComparison.Ordinal) == true || info.Request.Docker?.Endpoint.Contains(secret, StringComparison.Ordinal) == true)))
            throw new IOException("Сведения о ресурсах содержат закрытое значение.");
        return new(info, new ManagedCleanupService(Operations), async (request, token) =>
        {
            if (Documents != documents || EnvironmentSettings != environment || !documents.CanExecute || documents.HostPolicy?.IsTrusted != true ||
                !HistoryMappings.GetBindings(run.HistoryMapping, run.ManagedHistoryRoots).Contains(binding) || !ManagedHistoryIdentity.Matches(binding, entry.RunRoot))
                throw new IOException("Настройки или связь managed запуска изменились.");
            var inherited = System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
                .ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase);
            var values = await environment.CreateSnapshotAsync(inherited);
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
    public RunViewModel? RunDisplay => historicalDisplay ?? Run;
    public HistoryViewModel? History { get; private set; }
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
            display = new(Documents, EnvironmentSettings, Run.ExecutablePath, operations: Operations);
            await display.ObserveHistoryAsync(entry, secrets, ct, configurationPaths.GetKnown(entry.Project));
            historicalDisplay?.Dispose(); historicalDisplay = display; Changed(nameof(RunDisplay)); SelectedSection = 0;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { display?.Dispose(); Error = "Не удалось открыть безопасный просмотр результатов."; return false; }
    }
    public void ReturnToHistory()
    { historicalDisplay?.Dispose(); historicalDisplay = null; Changed(nameof(RunDisplay)); SelectedSection = 8; }
    public async Task<bool> RepeatHistoryAsync(HistoryEntry entry, CancellationToken ct)
    {
        if (Documents?.IsDirty == true)
        {
            var choice = await ResolveDirty(Documents, ct);
            if (choice == DirtySwitchChoice.Cancel) return false;
            if (choice == DirtySwitchChoice.Save) { if (!await SaveDocumentsAsync(ct)) return false; }
            else if (!await ReloadDocumentsAsync(ct)) return false;
        }
        if (Run?.PrepareRepeat(entry) != true) { Error = Run?.Error; return false; }
        historicalDisplay?.Dispose(); historicalDisplay = null; Changed(nameof(RunDisplay)); SelectedSection = 0;
        return true;
    }
}
