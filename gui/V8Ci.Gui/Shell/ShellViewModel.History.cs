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
    public RunViewModel? RunDisplay => historicalDisplay ?? Run;
    public HistoryViewModel? History { get; private set; }
    private void BindHistory()
    {
        historicalDisplay?.Dispose(); historicalDisplay = null; Changed(nameof(RunDisplay));
        if (SelectedProject is not { } project) return;
        if (!histories.TryGetValue(project.Id, out var history))
        {
            history = new(project, async () => new HistoryIndex(Operations,
                runModels.Values.Select(model => HistoryMappings.Apply(model.HistoryMapping, model.ManagedHistoryRoots)).ToArray(),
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
            display = new(Documents, EnvironmentSettings, Run.ExecutablePath);
            await display.ObserveHistoryAsync(entry, secrets, ct);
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
