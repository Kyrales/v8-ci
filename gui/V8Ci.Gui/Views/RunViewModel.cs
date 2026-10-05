using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Views;

public sealed record RunProfileChoice(string? Name, string Label);
public sealed record RunLogLine(DateTimeOffset Timestamp, string Source, string Text);

public sealed partial class RunViewModel : INotifyPropertyChanged, IDisposable
{
    private DocumentSet documents;
    private readonly ReadinessService checker;
    private readonly Func<IReadOnlyDictionary<string, string>> inheritedEnvironment;
    private long revision;
    private bool busy, active, disposed;
    private bool refreshingChoices;
    private bool refreshingReadiness;
    private ReadinessResult? readiness;
    private CancellationTokenSource? checking;
    private CliInvocation? invocation;
    private OperationSnapshot? activeSnapshot;
    private string executable, status = "Не проверено";
    private string? error, pipeline;
    private RunProfileChoice? profile;
    private bool staged, continuing, keepFailed;
    private string through = "", context = "", provider = "", handoffIn = "", handoffOut = "", dockerContext = "";
    public EnvironmentWorkspace EnvironmentSettings { get; private set; }
    public PolicyWorkspace? PolicySettings => documents.HostPolicy;
    public async Task<IReadOnlyList<string>> DiscoverStagedToolsAsync()
        => StagedPolicyDefaults.FindTools(executable, await EnvironmentSettings.CreateSnapshotAsync(inheritedEnvironment()));
    public void ApplyStagedPaths()
    {
        if (!InputsEditable || documents.HostPolicy is not { Settings.Staged: true } policy) return;
        if (string.IsNullOrWhiteSpace(handoffOut) && policy.Settings.Continuation.CiExportRoots.FirstOrDefault() is { } root)
            HandoffOut = Path.Combine(root, "handoff-" + Guid.NewGuid().ToString("N"));
    }
    public ObservableCollection<RunProfileChoice> Profiles { get; } = [];
    public ObservableCollection<string> Pipelines { get; } = [];
    public ObservableCollection<RunLogLine> Log { get; } = [];
    public ObservableCollection<PlannedStage> Plan { get; } = [];
    public string RepositoryPath => documents.Project.RepositoryPath;
    public bool IsBusy => busy;
    public bool IsActive => active;
    public bool InputsEditable => !busy && !active;
    public bool CanCheck => InputsEditable && SelectionValid && documents.CanExecute && documents.HostPolicy?.IsTrusted == true && File.Exists(executable);
    public bool CanRun => CanCheck && readiness?.CanRun == true;
    public bool CanCancel => checking is not null || active && invocation?.CanCancel == true;
    public string? Error { get => error; private set { error = value; Changed(); } }
    public string Status { get => status; private set { status = value; Changed(); } }
    public string Prerequisite => documents.IsDirty ? "Сохраните изменения" : documents.ImportGuard?.IsBlocked == true ? "Заполните настройки после копирования" :
        !documents.CanExecute ? "Проверьте настройки проекта" : documents.HostPolicy?.IsTrusted != true ? "Подтвердите политику хоста при сохранении" :
        !File.Exists(executable) ? "Не найден v8-ci.exe — укажите файл CLI" : !SelectionValid ? "Выберите pipeline и параметры запуска" : "";
    public string ExecutablePath { get => executable; set { if (!InputsEditable || executable == value) return; executable = value; Invalidate(); Changed(); } }
    public string? SelectedPipeline { get => pipeline; set { if (refreshingChoices || !InputsEditable || pipeline == value) return; pipeline = value; Invalidate(); Changed(); } }
    public RunProfileChoice? SelectedProfile { get => profile; set { if (refreshingChoices || !InputsEditable || profile == value) return; profile = value; Invalidate(); Changed(); Changed(nameof(IsDocker)); } }
    public bool IsStaged { get => staged; set { if (!InputsEditable || staged == value) return; staged = value; Invalidate(); Changed(); } }
    public bool IsContinuation { get => continuing; set { if (!InputsEditable || continuing == value) return; continuing = value; Invalidate(); Changed(); } }
    public bool KeepFailed { get => keepFailed; set { if (!InputsEditable || keepFailed == value) return; keepFailed = value; Invalidate(); Changed(); } }
    public string Through { get => through; set => Input(ref through, value); }
    public string ContextFile { get => context; set => Input(ref context, value); }
    public string CiProvider { get => provider; set => Input(ref provider, value); }
    public string HandoffIn { get => handoffIn; set => Input(ref handoffIn, value); }
    public string HandoffOut { get => handoffOut; set => Input(ref handoffOut, value); }
    public string DockerContext { get => dockerContext; set => Input(ref dockerContext, value); }
    public Task? Observation { get; private set; }
    public IReadOnlyList<string> ActiveLockedPaths => activeSnapshot?.LockedPaths ?? [];
    public bool IsDocker
    {
        get
        {
            try
            {
                var name = profile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
                return (name is null ? null : documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", name, "executor", "type"]))
                    is { } type ? type == "docker" : documents.ReadYamlScalar(documents.ConfigurationPath, ["executor", "type"]) == "docker";
            }
            catch (InvalidOperationException) { return false; }
        }
    }
    private bool SelectionValid => profile is not null && pipeline is not null && Pipelines.Contains(pipeline) && (!staged ||
        !string.IsNullOrWhiteSpace(through) && (string.IsNullOrWhiteSpace(context) != string.IsNullOrWhiteSpace(provider)) &&
        (!continuing ? !string.IsNullOrWhiteSpace(handoffOut) : !string.IsNullOrWhiteSpace(handoffIn)));

    public RunViewModel(DocumentSet documents, EnvironmentWorkspace environment, string? executable = null, ReadinessService? checker = null,
        Func<IReadOnlyDictionary<string, string>>? inheritedEnvironment = null)
    {
        this.documents = documents; EnvironmentSettings = environment;
        this.executable = executable ?? Path.Combine(AppContext.BaseDirectory, "v8-ci.exe");
        this.checker = checker ?? new();
        this.inheritedEnvironment = inheritedEnvironment ?? (() => Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase));
        Subscribe(); RefreshChoices(true);
    }

    public void SetWorkspace(DocumentSet next, EnvironmentWorkspace environment)
    {
        Unsubscribe(); documents = next; EnvironmentSettings = environment; Subscribe(); if (!active) RefreshChoices(false); Invalidate();
        Changed(nameof(RepositoryPath));
    }
    private void Subscribe() { documents.Changed += ConfigurationChanged; if (documents.HostPolicy is { } policy) policy.Updated += PolicyChanged; }
    private void Unsubscribe() { documents.Changed -= ConfigurationChanged; if (documents.HostPolicy is { } policy) policy.Updated -= PolicyChanged; }
    private void PolicyChanged(object? sender, EventArgs e)
    {
        if (readiness is not null && (documents.IsDirty || documents.HostPolicy is not { IsTrusted: true, Preview: { } preview } ||
            readiness.FileHashes.GetValueOrDefault(preview.Path) != preview.FileHash)) Invalidate();
        else AvailabilityChanged();
    }
    private void ConfigurationChanged(object? sender, EventArgs e) { if (!active) RefreshChoices(false); Invalidate(); }
    private void RefreshChoices(bool initial)
    {
        refreshingChoices = true;
        try
        {
            var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
            var defaultProfile = form.ReadValue(["default_profile"])?.GetValue<string>();
            var selectedName = profile?.Name;
            Profiles.Clear(); Profiles.Add(new(null, defaultProfile is null ? "Основной" : "По умолчанию · " + defaultProfile));
            if (form.ReadValue(["profiles"]) is JsonObject profiles) foreach (var pair in profiles) Profiles.Add(new(pair.Key, pair.Key));
            profile = initial && defaultProfile is not null ? Profiles.FirstOrDefault(item => item.Name == defaultProfile) : Profiles.FirstOrDefault(item => item.Name == selectedName);
            Pipelines.Clear(); if (form.ReadValue(["pipelines"]) is JsonObject pipelines) foreach (var pair in pipelines) Pipelines.Add(pair.Key);
            if (initial) pipeline = form.ReadValue(["default_pipeline"])?.GetValue<string>();
            if (pipeline is not null && !Pipelines.Contains(pipeline)) pipeline = null;
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException) { Profiles.Clear(); Pipelines.Clear(); profile = null; pipeline = null; }
        Changed(nameof(SelectedProfile)); Changed(nameof(SelectedPipeline)); Changed(nameof(IsDocker)); AvailabilityChanged();
        refreshingChoices = false;
    }
    private void Input(ref string field, string value, [CallerMemberName] string? name = null)
    { if (!InputsEditable || field == value) return; field = value; Invalidate(); Changed(name); }
    private void Invalidate() { revision++; readiness = null; if (!active) { Status = "Не проверено"; Plan.Clear(); } AvailabilityChanged(); }
    private void AvailabilityChanged() { foreach (var name in new[] { nameof(CanCheck), nameof(CanRun), nameof(CanCancel), nameof(InputsEditable), nameof(IsBusy), nameof(IsActive), nameof(Prerequisite), nameof(ActiveLockedPaths) }) Changed(name); }
    private void Busy(bool value) { busy = value; AvailabilityChanged(); }

    private async Task<OperationSnapshot> BuildAsync(bool plan)
    {
        var environment = await EnvironmentSettings.CreateSnapshotAsync(inheritedEnvironment());
        var sensitive = SensitiveValuesCollector.Collect(documents, EnvironmentSettings, environment);
        CliRequest request;
        if (plan) request = new PlanRequest(pipeline!, profile!.Name);
        else
        {
            var options = staged ? new StagedOptions(through, Empty(context), Empty(provider), continuing ? Empty(handoffIn) : null, Empty(handoffOut)) : null;
            request = continuing && staged ? new ContinueRequest(options!) : new RunRequest(new(profile!.Name, pipeline!, keepFailed), options);
        }
        return new CommandBuilder(executable).Create(documents.Project, documents, request, environment, sensitive, Empty(dockerContext));
    }
    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    public async Task<bool> RefreshReadinessAsync(CancellationToken ct)
    {
        if (disposed || busy || active || refreshingReadiness || readiness is not { CanRun: true } ready) return false;
        refreshingReadiness = true;
        try
        {
            var current = await ready.IsCurrentAsync(ready.PreparedSnapshot, ct);
            if (!ReferenceEquals(readiness, ready) || disposed || busy || active) return false;
            if (!current)
            {
                Invalidate(); Error = "Настройки, CLI или Docker изменились. Повторите проверку.";
            }
            return current;
        }
        finally { refreshingReadiness = false; }
    }

    public async Task<bool> CheckAsync(CancellationToken ct)
    {
        if (!CanCheck) return false;
        var startedRevision = revision; Error = null; Status = "Проверка…";
        checking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Busy(true);
        try
        {
            var snapshot = await BuildAsync(false);
            var result = await checker.CheckAsync(snapshot, checking.Token);
            if (startedRevision != revision) { Error = "Настройки изменились во время проверки."; return false; }
            readiness = result;
            Error = result.CanRun ? null : string.Join("\n", result.Diagnostics);
            Status = result.CanRun ? "Готово к запуску" : "Проверка не пройдена";
            return result.CanRun;
        }
        catch (OperationCanceledException) { Status = "Проверка отменена"; return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException)
        { Error = "Не удалось проверить настройки и зависимости."; Status = "Проверка не пройдена"; return false; }
        finally { checking.Dispose(); checking = null; Busy(false); }
    }

    public async Task<bool> ShowPlanAsync(CancellationToken ct)
    {
        if (!CanCheck) return false;
        checking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(checking.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        CliInvocation? child = null;
        Busy(true); Error = null;
        var startedRevision = revision;
        try
        {
            var snapshot = await BuildAsync(true);
            var compatibility = await new CliCompatibility().CheckAsync(snapshot, deadline.Token);
            if (!compatibility.CanRun) { Error = string.Join("\n", compatibility.Diagnostics); return false; }
            // Plan is a standalone JSON document; GUI event mode sends it to stderr.
            var probe = new OperationSnapshot(snapshot.Id, snapshot.Project, snapshot.Kind, snapshot.Executable,
                snapshot.Arguments.Where(argument => argument is not ("--gui-events" or "--gui-control")).ToArray(), snapshot.WorkingDirectory,
                snapshot.Environment, snapshot.LockedPaths, sensitiveValues: []);
            child = await new CliClient().StartAsync(probe, deadline.Token);
            var diagnosticSecrets = snapshot.SensitiveValues.SelectMany(value => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))
                .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
            var text = new System.Text.StringBuilder(); var oversized = false;
            await foreach (var line in child.Output.ReadAllAsync(deadline.Token))
            {
                if (line.Stream == CliOutputStream.StandardOutput)
                {
                    if (text.Length + line.Text.Length > 1024 * 1024) oversized = true;
                    else text.AppendLine(line.Text);
                }
                else
                {
                    var safe = line.Text;
                    foreach (var secret in diagnosticSecrets) safe = safe.Replace(secret, "[скрыто]", StringComparison.Ordinal);
                    Append(line with { Text = safe });
                }
            }
            if (await child.Completion.WaitAsync(deadline.Token) != 0 || oversized || child.DroppedOutputLines != 0 || startedRevision != revision ||
                !await ReadinessService.FilesMatchAsync(snapshot, deadline.Token)) { Plan.Clear(); Error = "План не получен или настройки изменились."; return false; }
            var stages = CliPlan.Parse(text.ToString(), snapshot.SensitiveValues); Plan.Clear(); foreach (var stage in stages) Plan.Add(stage);
            return true;
        }
        catch (OperationCanceledException)
        {
            if (child is not null)
            {
                try { await child.StopProbeAsync(); }
                catch (Exception error) when (error is IOException or TimeoutException) { Error = "Не удалось завершить просмотр плана CLI."; return false; }
            }
            Plan.Clear();
            Error = checking.IsCancellationRequested ? null : "CLI не вернул план за 30 секунд.";
            Status = checking.IsCancellationRequested ? "Просмотр плана отменён" : "Просмотр плана прерван";
            return false;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException)
        { Error = "Не удалось получить план CLI."; return false; }
        finally { checking.Dispose(); checking = null; Busy(false); }
    }

    public async Task<CliInvocation?> StartAsync(CancellationToken ct)
    {
        if (!CanRun || readiness is null) return null;
        Busy(true); Error = null;
        try
        {
            var ready = readiness;
            var startingRevision = revision;
            if (!await ready.IsCurrentAsync(ready.PreparedSnapshot, ct) || startingRevision != revision || !documents.CanExecute || documents.HostPolicy?.IsTrusted != true)
            { Invalidate(); Error = "Настройки, CLI или Docker изменились. Повторите проверку."; return null; }
            StartTracking(ready.PreparedSnapshot);
            invocation = await new CliClient().StartAsync(ready.PreparedSnapshot, ct);
            activeSnapshot = ready.PreparedSnapshot; active = true; Status = "Выполняется"; Observation = ObserveAsync(invocation);
            return invocation;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { Error = "Не удалось запустить CLI."; Invalidate(); return null; }
        finally { Busy(false); }
    }
    private async Task ObserveAsync(CliInvocation child)
    {
        try
        {
            await foreach (var line in child.Output.ReadAllAsync())
            {
                if (line.Stream == CliOutputStream.StandardOutput) await ConsumeRunEventAsync(line);
                else Append(line);
            }
            var exit = await child.Completion;
            await CompleteTrackingAsync(exit);
            Status = exit switch { 0 => "Команда завершена", 130 => "Отменено", _ => $"Завершено с кодом {exit}" };
            if (child.DroppedOutputLines != 0) Append(new(CliOutputStream.StandardError, $"Пропущено строк: {child.DroppedOutputLines}."));
        }
        catch (Exception exception) when (exception is IOException or InvalidOperationException) { Status = "Состояние неизвестно"; Error = "Проверьте состояние запуска и журнал CLI."; }
        finally { StopTracking(); active = false; activeSnapshot = null; invocation = null; readiness = null; RefreshChoices(false); AvailabilityChanged(); }
    }
    private void Append(CliOutput line)
    {
        if (disposed) return;
        if (Log.Count == 2000) Log.RemoveAt(0);
        Log.Add(new(DateTimeOffset.Now, line.Stream == CliOutputStream.StandardError ? "stderr" : "stdout", line.Text));
    }
    public async Task CancelAsync()
    {
        if (checking is not null) { Status = "Отмена…"; checking.Cancel(); return; }
        if (invocation is { CanCancel: true } child) { Status = "Отмена…"; await child.SendCancelAsync(); }
    }
    public void Dispose() { disposed = true; Unsubscribe(); checking?.Cancel(); StopTracking(); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
