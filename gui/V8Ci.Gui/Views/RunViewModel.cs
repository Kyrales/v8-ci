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
    private readonly OperationRegistry? operations;
    private readonly V8Ci.Gui.Servers.LocalImageSettingsStore? localImages;
    private Guid? activeOperationId;
    public Guid? ActiveOperationId => activeOperationId;
    private readonly Func<IReadOnlyDictionary<string, string>> inheritedEnvironment;
    private long revision;
    private bool busy, active, disposed;
    private bool refreshingChoices;
    private bool refreshingReadiness;
    private ReadinessResult? readiness;
    public Func<string, Task<bool>> ConfirmUpdatedDockerImage { get; set; } = _ => Task.FromResult(false);
    public Func<CancellationToken, Task<bool>> SaveUpdatedDockerImage { get; set; } = _ => Task.FromResult(false);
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
    private Guid? displayedOperationId;
    public Guid? DisplayOperationId => displayedOperationId ?? recoveredOperationId;
    public bool IsActive => active || recoveredAlive;
    public bool InputsEditable => !IsRemoteMode && !IsHistoryMode && !busy && !IsActive;
    public bool CanPrepare => InputsEditable && !WorkspaceBlocked && !documents.IsDirty && File.Exists(executable);
    public bool CanCheck => InputsEditable && !WorkspaceBlocked && SelectionValid && documents.CanExecute && documents.HostPolicy?.IsTrusted == true && File.Exists(executable);
    private bool WorkspaceBlocked => operations?.Diagnostic is not null || operations?.Active.Any(record => record.Id != activeOperationId &&
        (record.Project.Id == documents.Project.Id || record.LockedPaths.Intersect(documents.Documents.Select(document => document.Path), StringComparer.OrdinalIgnoreCase).Any()) &&
        !(record.Project.Id == documents.Project.Id && record.ConfigurationPath == documents.ConfigurationPath && record.Kind is OperationKind.Run or OperationKind.Validate or OperationKind.Plan && record.State is not (OperationState.Unknown or OperationState.Interrupted))) == true;
    public bool CanRun => CanCheck && readiness?.CanRun == true && SelectionIsCurrent();
    private bool startingWithCheck;
    public bool CanStart => CanPrepare && !startingWithCheck && (!IsPartialPipeline || StageSelection is { ValidationError: null });
    public bool CanCancel => checking is not null || active && invocation?.CanCancel == true;
    public string? Error { get => error; private set { error = value; Changed(); Changed(nameof(Prerequisite)); } }
    public string Status { get => status; private set { status = value; Changed(); } }
    private string PrerequisiteReason => WorkspaceBlocked ? "Проект или его файлы заняты другой операцией" : documents.IsDirty ? "Сохраните изменения" : documents.ImportGuard?.IsBlocked == true ? "Заполните настройки после копирования" :
        !documents.CanExecute ? "Проверьте настройки проекта" : documents.HostPolicy?.IsTrusted != true && !AutomaticGeneratedPolicy ? "Подтвердите политику хоста при сохранении" :
        !File.Exists(executable) ? "Не найден v8-ci.exe — укажите файл CLI" : !SelectionValid ? "Выберите pipeline и параметры запуска" : "";
    public string Prerequisite => PrerequisiteReason == Error ? "" : PrerequisiteReason;
    private bool AutomaticGeneratedPolicy => documents.HostPolicy is { AutomaticallyTrustGenerated: true, IsExternal: false };
    public string ExecutablePath { get => executable; set { if (!InputsEditable || executable == value) return; executable = value; Invalidate(); Changed(); } }
    public bool NeedsPolicyReview => documents.HostPolicy is { IsTrusted: false } && !AutomaticGeneratedPolicy && InputsEditable;
    public string? SelectedPipeline { get => pipeline; set { if (refreshingChoices || !InputsEditable || pipeline == value) return; pipelineSelectedExplicitly = true; pipeline = value; InvalidateCatalog(); Changed(); SegmentChoicesChanged(); } }
    public RunProfileChoice? SelectedProfile { get => profile; set { if (refreshingChoices || !InputsEditable || profile == value) return; profileSelectedExplicitly = true; profile = value; documents.HostPolicy?.SelectProfile(profile?.Name); InvalidateCatalog(); Changed(); Changed(nameof(IsDocker)); Changed(nameof(EffectiveProfileName)); Changed(nameof(RunImageSummary)); Changed(nameof(RunImageReference)); } }
    public bool IsStaged { get => staged; set { if (!InputsEditable || staged == value) return; staged = value; Invalidate(); Changed(); SegmentChoicesChanged(); } }
    public bool IsContinuation { get => continuing; set { if (!InputsEditable || continuing == value) return; continuing = value; if (!value) handoffIn = ""; Invalidate(); Changed(); Changed(nameof(HandoffIn)); SegmentChoicesChanged(); } }
    public bool KeepFailed { get => keepFailed; set { if (!InputsEditable || keepFailed == value) return; keepFailed = value; Invalidate(); Changed(); } }
    public string Through { get => through; set => Input(ref through, value ?? ""); }
    public string ContextFile { get => context; set { if (!InputsEditable) return; if (!string.IsNullOrWhiteSpace(value)) { provider = ""; Changed(nameof(CiProvider)); } Input(ref context, value); SegmentChoicesChanged(); } }
    public string CiProvider { get => provider; set { if (!InputsEditable) return; if (!string.IsNullOrWhiteSpace(value)) { context = ""; Changed(nameof(ContextFile)); } Input(ref provider, value); SegmentChoicesChanged(); } }
    public string HandoffIn { get => handoffIn; set { Input(ref handoffIn, value); SegmentChoicesChanged(); } }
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
    private bool SelectionValid => (IsContinuing || profile is not null && pipeline is not null && Pipelines.Contains(pipeline)) && (!staged ||
        !string.IsNullOrWhiteSpace(through) && (string.IsNullOrWhiteSpace(context) != string.IsNullOrWhiteSpace(provider)) &&
        (!continuing ? !string.IsNullOrWhiteSpace(handoffOut) : !string.IsNullOrWhiteSpace(handoffIn)));

    public RunViewModel(DocumentSet documents, EnvironmentWorkspace environment, string? executable = null, ReadinessService? checker = null,
        Func<IReadOnlyDictionary<string, string>>? inheritedEnvironment = null, OperationRegistry? operations = null,
        V8Ci.Gui.Servers.LocalImageSettingsStore? localImages = null)
    {
        this.documents = documents; EnvironmentSettings = environment;
        this.executable = executable ?? Path.Combine(AppContext.BaseDirectory, "v8-ci.exe");
        this.checker = checker ?? new();
        this.operations = operations;
        this.localImages = localImages;
        if (operations is not null) operations.Changed += AvailabilityChanged;
        this.inheritedEnvironment = inheritedEnvironment ?? (() => Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase));
        Subscribe(); RefreshChoices(true);
    }

    public void SetWorkspace(DocumentSet next, EnvironmentWorkspace environment)
    {
        oneRunImage=null; Unsubscribe(); documents = next; EnvironmentSettings = environment; Subscribe(); if (!active) RefreshChoices(false); InvalidateCatalog();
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
    private void ConfigurationChanged(object? sender, EventArgs e) { if (!active) RefreshChoices(false); if (catalogInputs is not null && catalogInputs != CatalogInputIdentity) InvalidateCatalog(); else Invalidate(); }
    private string? configuredDefaultProfile, configuredDefaultPipeline;
    private bool pipelineSelectedExplicitly, profileSelectedExplicitly;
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
            profile = (initial || !profileSelectedExplicitly && selectedName == configuredDefaultProfile) && defaultProfile is not null ? Profiles.FirstOrDefault(item => item.Name == defaultProfile) : Profiles.FirstOrDefault(item => item.Name == selectedName);
            profile ??= Profiles.FirstOrDefault(item => item.Name == defaultProfile) ?? Profiles.FirstOrDefault();
            Pipelines.Clear(); if (form.ReadValue(["pipelines"]) is JsonObject pipelines) foreach (var pair in pipelines) Pipelines.Add(pair.Key);
            var defaultPipeline = form.ReadValue(["default_pipeline"])?.GetValue<string>();
            if (initial || pipeline is null || !pipelineSelectedExplicitly && pipeline == configuredDefaultPipeline || !Pipelines.Contains(pipeline)) pipeline = defaultPipeline;
            if (pipeline is not null && !Pipelines.Contains(pipeline)) pipeline = null;
            configuredDefaultProfile = defaultProfile; configuredDefaultPipeline = defaultPipeline;
        }
        catch (Exception exception) when (exception is InvalidOperationException or JsonException) { Profiles.Clear(); Pipelines.Clear(); profile = null; pipeline = null; }
        documents.HostPolicy?.SelectProfile(profile?.Name);
        Changed(nameof(SelectedProfile)); Changed(nameof(SelectedPipeline)); Changed(nameof(IsDocker)); Changed(nameof(EffectiveProfileName)); Changed(nameof(RunImageSummary)); Changed(nameof(RunImageReference)); SegmentChoicesChanged(); AvailabilityChanged();
        refreshingChoices = false;
    }
    private void Input(ref string field, string value, [CallerMemberName] string? name = null)
    { if (!InputsEditable || field == value) return; field = value; Invalidate(); Changed(name); }
    private void Invalidate() { revision++; readiness = null; if (!active) { Status = "Не проверено"; if (StageSelection is null) Plan.Clear(); } AvailabilityChanged(); }
    private void AvailabilityChanged() { foreach (var name in new[] { nameof(CanPrepare), nameof(CanCheck), nameof(CanRun), nameof(CanStart), nameof(CanCancel), nameof(InputsEditable), nameof(IsBusy), nameof(IsActive), nameof(Prerequisite), nameof(NeedsPolicyReview), nameof(ActiveLockedPaths), nameof(ActiveOperationId) }) Changed(name); }
    private void Busy(bool value) { busy = value; AvailabilityChanged(); }

    private async Task<OperationSnapshot> BuildAsync(bool plan, bool catalogOnly = false)
    {
        var environment = await EnvironmentSettings.CreateSnapshotAsync(inheritedEnvironment(), catalogOnly ? [] : SelectedStageKinds);
        var sensitive = SensitiveValuesCollector.Collect(documents, EnvironmentSettings, environment);
        CliRequest request;
        if (plan) request = new PlanRequest(pipeline!, profile!.Name, catalogOnly ? null : OnlyStageIds, catalogOnly);
        else
        {
            var options = staged ? new StagedOptions(through, Empty(context), Empty(provider), continuing ? Empty(handoffIn) : null, Empty(handoffOut)) : null;
            request = continuing && staged ? new ContinueRequest(options!) : new RunRequest(new(profile!.Name, pipeline!, keepFailed), options, OnlyStageIds: OnlyStageIds);
        }
        return new CommandBuilder(executable, localImages, oneRunImage).Create(documents.Project, documents, request, environment, sensitive, Empty(dockerContext), catalogOnly ? null : SelectionSnapshot);
    }
    private static string? Empty(string value) => string.IsNullOrWhiteSpace(value) ? null : value;

    private async Task<bool> AllureProjectIsCurrentAsync(OperationSnapshot prepared)
    {
        if (!EnvironmentSettings.RequiresAllureFor(SelectedStageKinds)) return true;
        try
        {
            var current = await EnvironmentSettings.CreateSnapshotAsync(inheritedEnvironment(), SelectedStageKinds);
            return current.GetValueOrDefault("ALLURE_PROJECT_ID") == prepared.Environment.GetValueOrDefault("ALLURE_PROJECT_ID");
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException) { return false; }
    }

    public async Task<bool> RefreshReadinessAsync(CancellationToken ct)
    {
        if (disposed || busy || active || refreshingReadiness || readiness is not { CanRun: true } ready) return false;
        refreshingReadiness = true;
        try
        {
            var current = WorkingImageIsCurrent(ready.PreparedSnapshot) && SelectionIsCurrent() && await ready.IsCurrentAsync(ready.PreparedSnapshot, ct) && await AllureProjectIsCurrentAsync(ready.PreparedSnapshot);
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
        if (!await ReloadSettingsAsync(ct)) return false;
        if (IsPartialPipeline && !IsContinuing && StageSelection is null && !await ShowPlanAsync(ct, true)) return false;
        if (IsPartialPipeline && (StageSelection is null || StageSelection.ValidationError is not null))
        { Error = StageSelection?.ValidationError ?? "Каталог этапов не получен. Обновите CLI и повторите просмотр плана."; Status = "Проверка не пройдена"; return false; }
        if (await CheckOnceAsync(ct)) return true;
        if (!CanCheck || readiness is not { UpdatedDockerImage: { } updated } result) return false;
        var source = documents; var startedRevision = revision;
        Busy(true);
        try
        {
            if (!await ConfirmUpdatedDockerImage("Образ обновлён вне GUI\n\n" + updated.ImageReference +
                "\n\nИспользовать новую сборку для CI? Имя образа останется прежним. Выбор будет сохранён, затем проверка продолжится."))
            { Error = null; Status = "Новая сборка не подтверждена · запуск отменён"; return false; }
            ct.ThrowIfCancellationRequested();
            if (!ReferenceEquals(source, documents) || startedRevision != revision ||
                !await ReadinessService.FilesMatchAsync(result.PreparedSnapshot, ct) ||
                !await checker.IsDockerImageCurrentAsync(result.PreparedSnapshot, updated, ct))
            { Invalidate(); Error = "Образ или настройки изменились во время подтверждения. Повторите проверку."; return false; }
            var image = new V8Ci.Gui.Docker.DockerImage(updated.ImageReference, updated.ImageId, 0, updated.Context, updated.Endpoint, updated.ContextFingerprint);
            var localKey = V8Ci.Gui.Servers.LocalProjectKey.From(documents);
            var preferences = localImages?.Read(localKey);
            var localProfile = SelectedProfile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
            var localBinding = preferences?.Bindings.SingleOrDefault(value => value.Profile == localProfile && value.Image.Reference == updated.ImageReference);
            if(oneRunImage is {} temporary)
                oneRunImage=temporary with{Image=image};
            else if(preferences?.WorkingImage is { } working && working.Image.Reference==updated.ImageReference)
            {
                if(working.Image.Id!=ReadinessService.Argument(result.PreparedSnapshot.Arguments,"--expected-docker-image-id"))
                    throw new IOException("Рабочий образ изменился во время подтверждения.");
                await localImages!.SaveAsync(localKey,preferences with{WorkingImage=working with{Image=image},PreviousImage=V8Ci.Gui.Docker.LocalImageApplication.RollbackImage(working)},ct);
            }
            else if (localBinding is not null)
            {
                var expected = ReadinessService.Argument(result.PreparedSnapshot.Arguments, "--expected-docker-image-id");
                if (preferences!.PendingApply is not null || localBinding.Image.Id != expected || localBinding.Image.Context != updated.Context || localBinding.Image.Endpoint != updated.Endpoint)
                    throw new IOException("Локальная привязка образа изменена во время подтверждения.");
                await localImages!.SaveAsync(localKey, preferences with { Bindings = preferences.Bindings.Select(value =>
                    value.EngineId == localBinding.EngineId && value.Image.Reference == updated.ImageReference && value.Image.Context == updated.Context &&
                    value.Image.Endpoint == updated.Endpoint && value.Image.Id == expected ? value with { Image = image } : value).ToArray() }, ct);
            }
            else
            {
                var settings = await V8Ci.Gui.Docker.ImageSettings.LoadAsync(documents, ct);
                foreach (var name in Profiles.Select(choice => choice.Name).Append(EffectiveProfileName).Distinct().ToArray())
                {
                    var previous = V8Ci.Gui.Docker.ImageSettings.AppliedImage(documents, name, updated.ImageReference);
                    if (previous is not null && previous.Context == updated.Context && previous.Endpoint == updated.Endpoint)
                        settings.RecordAppliedImage(name, image);
                }
                if (settings.Document.NeedsDiffApproval) documents.ApproveRewrite(settings.Document.Path, settings.Document.DraftHash);
                if (!await SaveUpdatedDockerImage(ct) || documents.IsDirty)
                { Error = "Не удалось сохранить выбор новой сборки. Сохраните настройки и повторите проверку."; return false; }
            }
        }
        catch (OperationCanceledException) { Status = "Проверка отменена"; return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or InvalidOperationException or JsonException or ArgumentException)
        { Error = "Не удалось подтвердить обновлённый образ. Проверьте Docker и сохранение настроек."; return false; }
        finally { Busy(false); }
        return await CheckOnceAsync(ct);
    }

    private async Task<bool> ReloadSettingsAsync(CancellationToken ct, bool structuralOnly = false)
    {
        if (!InputsEditable || WorkspaceBlocked) return false;
        ClearDisplayedRun();
        Busy(true); Error = null;
        try
        {
            await documents.ReloadSourceDocumentsAsync(ct);
            if (documents.CanExecute && documents.HostPolicy is { } policy)
            {
                if (!structuralOnly && AutomaticGeneratedPolicy)
                {
                    if (IsPartialPipeline) await policy.RefreshSavedAsync(ct);
                    else await policy.RefreshAsync(ct);
                    if (!policy.IsTrusted)
                    {
                        if (IsPartialPipeline) await policy.RefreshAsync(ct);
                        if (policy.Preview is null) throw new InvalidOperationException(policy.Diagnostic ?? "Не удалось подготовить доступы проекта.");
                        var generated = documents.Get(policy.EffectivePath);
                        var previousDraft = generated.Draft;
                        var previousOriginal = generated.OriginalText;
                        try
                        {
                            var saved = await new SaveCoordinator().SaveOnlyAsync(documents, operations?.GetLockedPaths() ?? new HashSet<string>(),
                                new HashSet<string>(StringComparer.OrdinalIgnoreCase) { policy.EffectivePath }, ct);
                            if (!saved.Success || !policy.IsTrusted)
                                throw new InvalidOperationException(string.Join("\n", saved.Diagnostics.DefaultIfEmpty("Не удалось сохранить доступы проекта.")));
                        }
                        finally
                        {
                            // A failed attempt must not turn a clean project into an unsaved policy draft.
                            // Preserve real writes and recovery journals for the normal recovery flow.
                            if (!policy.IsTrusted && generated.OriginalText == previousOriginal && documents.Recovery is null && !documents.HasUnresolvedWrites)
                                generated.Draft = previousDraft;
                        }
                    }
                }
                else if (structuralOnly || IsPartialPipeline) await policy.RefreshSavedAsync(ct);
                else await policy.RefreshAsync(ct);
            }
            if (documents.CanExecute && SelectionValid && (structuralOnly || documents.HostPolicy?.IsTrusted == true)) return true;
            Invalidate();
            Error = documents.SourceDocuments.SelectMany(document => document.Diagnostics)
                .Select(diagnostic => diagnostic.DisplayMessage).FirstOrDefault() ?? Prerequisite;
            Status = "Проверка не пройдена";
            return false;
        }
        catch (OperationCanceledException) { Invalidate(); Status = "Проверка отменена"; return false; }
        catch (InvalidOperationException exception) { Invalidate(); Error = exception.Message; Status = "Проверка не пройдена"; return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or System.Text.DecoderFallbackException)
        { Invalidate(); Error = "Не удалось перечитать файлы настроек. Проверьте доступность файлов и их кодировку."; Status = "Проверка не пройдена"; return false; }
        finally { Busy(false); }
    }

    private async Task<bool> CheckOnceAsync(CancellationToken ct)
    {
        if (!CanCheck) return false;
        ClearDisplayedRun();
        var startedRevision = revision; Error = null; Status = "Проверка…";
        checking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        Busy(true);
        CliInvocation? child = null;
        var ui = SynchronizationContext.Current;
        try
        {
            var snapshot = await BuildAsync(false);
            ReserveProbe(snapshot.WithOperation(snapshot.Id, OperationKind.Validate));
            var result = await checker.CheckAsync(snapshot, checking.Token, launched => OnContextAsync(ui, () =>
            {
                child = launched;
                AttachOwnedProcess(launched);
            }));
            if (startedRevision != revision) { Error = "Настройки изменились во время проверки."; return false; }
            readiness = result;
            foreach (var diagnostic in result.TechnicalDiagnostics)
                Append(new(CliOutputStream.StandardError, diagnostic));
            Error = result.CanRun ? null : string.Join("\n", result.Diagnostics);
            Status = result.CanRun ? "Готово к запуску" : "Проверка не пройдена";
            return result.CanRun;
        }
        catch (OperationCanceledException) { Status = "Проверка отменена"; return false; }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException or KeyNotFoundException or FormatException)
        { Error = "Не удалось проверить настройки и зависимости."; Status = "Проверка не пройдена"; return false; }
        finally { FinishProbe(child); checking.Dispose(); checking = null; Busy(false); }
    }

    public async Task<bool> ShowPlanAsync(CancellationToken ct, bool catalogOnly = false)
    {
        if (!await ReloadSettingsAsync(ct, catalogOnly)) return false;
        if (!(catalogOnly ? CanPrepare && SelectionValid : CanCheck)) return false;
        if (IsContinuing)
        {
            try
            {
                ct.ThrowIfCancellationRequested(); ClearDisplayedRun(); Plan.Clear();
                foreach (var stage in ReadContinuationPlan()) Plan.Add(stage);
                Status = "План исходной сборки · проверка пакета перед запуском"; Error = null; return true;
            }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or KeyNotFoundException or FormatException)
            { Error = "Не удалось прочитать план пакета состояния. Проверьте каталог и целостность пакета."; return false; }
        }
        ClearDisplayedRun();
        checking = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(checking.Token);
        deadline.CancelAfter(TimeSpan.FromSeconds(30));
        CliInvocation? child = null;
        Busy(true); Error = null;
        var startedRevision = revision;
        try
        {
            var snapshot = await BuildAsync(true, catalogOnly);
            ReserveProbe(snapshot);
            var compatibility = await new CliCompatibility().CheckAsync(snapshot, deadline.Token);
            if (!compatibility.CanRun) { Error = string.Join("\n", compatibility.Diagnostics); return false; }
            // Plan is a standalone JSON document; GUI event mode sends it to stderr.
            var probe = new OperationSnapshot(snapshot.Id, snapshot.Project, snapshot.Kind, snapshot.Executable,
                snapshot.Arguments.Where(argument => argument is not ("--gui-events" or "--gui-control")).ToArray(), snapshot.WorkingDirectory,
                snapshot.Environment, snapshot.LockedPaths, sensitiveValues: []);
            child = await new CliClient().StartAsync(probe, deadline.Token);
            AttachOwnedProcess(child);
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
            using var parsed = JsonDocument.Parse(text.ToString());
            if (parsed.RootElement.TryGetProperty("selection_catalog", out _)) ApplySelectionCatalog(Runs.StageSelectionCatalog.Parse(text.ToString(), snapshot.SensitiveValues));
            else {
                var stages = CliPlan.Parse(text.ToString(), snapshot.SensitiveValues); Plan.Clear(); foreach (var stage in stages) Plan.Add(stage);
                if (IsPartialPipeline) { Error = "CLI не поддерживает выбор этапов. Обновите v8-ci до версии 0.1.18 или новее."; return false; }
            }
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
        finally
        {
            if (child is not null && !child.Completion.IsCompleted)
                try { await child.StopProbeAsync(); }
                catch (Exception failure) when (failure is IOException or TimeoutException) { Error = "Не удалось завершить просмотр плана CLI."; }
            FinishProbe(child); checking.Dispose(); checking = null; Busy(false);
        }
    }

    private void ReserveProbe(OperationSnapshot snapshot)
    {
        if (operations is not null) activeOperationId = operations.Reserve(snapshot).Id;
        activeSnapshot = snapshot;
        AvailabilityChanged();
    }
    private void AttachOwnedProcess(CliInvocation child)
    {
        if (activeOperationId is not { } id) return;
        try { operations!.AttachProcess(id, child.Identity); }
        catch (IOException) { Error = "CLI запущен, но не удалось обновить реестр операций. Дождитесь завершения проверки."; }
    }
    private void FinishProbe(CliInvocation? child)
    {
        if (activeOperationId is { } id && (child is null || child.Completion.IsCompletedSuccessfully))
            try { operations!.Release(id, child is null ? 1 : child.Completion.Result); }
            catch (IOException) { Error = "Не удалось обновить реестр завершённой проверки. Выполните проверку восстановления."; }
        activeOperationId = null; activeSnapshot = null;
    }
    private static Task OnContextAsync(SynchronizationContext? context, Action action)
    {
        if (context is null || ReferenceEquals(context, SynchronizationContext.Current)) { action(); return Task.CompletedTask; }
        var completion = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        context.Post(_ => { try { action(); completion.SetResult(); } catch (Exception failure) { completion.SetException(failure); } }, null);
        return completion.Task;
    }

    public async Task<CliInvocation?> StartWithCheckAsync(CancellationToken ct)
    {
        if (!CanStart) return null;
        startingWithCheck = true; Changed(nameof(CanStart));
        try
        {
            if (!await RefreshReadinessAsync(ct) && !await CheckAsync(ct)) return null;
            return await StartAsync(ct);
        }
        finally { startingWithCheck = false; Changed(nameof(CanStart)); }
    }

    public async Task<CliInvocation?> StartAsync(CancellationToken ct)
    {
        if (!CanRun || readiness is null) return null;
        Busy(true); Error = null; Status = "Подготовка запуска…";
        StartTracking(readiness.PreparedSnapshot);
        Log.Clear();
        try
        {
            var ready = readiness;
            var startingRevision = revision;
            var branch = await V8Ci.Gui.Projects.GitBranch.ReadAsync(documents.Project.RepositoryPath);
            if (!WorkingImageIsCurrent(ready.PreparedSnapshot) || !SelectionIsCurrent() || !await ready.IsCurrentAsync(ready.PreparedSnapshot, ct) || !await AllureProjectIsCurrentAsync(ready.PreparedSnapshot) || startingRevision != revision || !documents.CanExecute || documents.HostPolicy?.IsTrusted != true)
            { Invalidate(); Error = "Настройки, CLI или Docker изменились. Повторите проверку."; return null; }
            var launch = ready.PreparedSnapshot.WithOperation(Guid.NewGuid()) with
                { GitBranchName = branch };
            resultBranch = branch; Changed(nameof(ResultBranchLabel));
            if (operations is not null) activeOperationId = operations.Reserve(launch).Id;
            if(!WorkingImageIsCurrent(launch))throw new InvalidOperationException("Рабочий образ изменился. Повторите проверку.");
            displayedOperationId = launch.Id;
            invocation = await new CliClient().StartAsync(launch, ct);
            activeSnapshot = launch; active = true; Status = "Выполняется";
            if (activeOperationId is { } operationId)
                try { operations!.AttachProcess(operationId, invocation.Identity); }
                catch (IOException) { Error = "CLI запущен, но не удалось обновить реестр операций. Не закрывайте GUI до завершения."; }
            Observation = ObserveAsync(invocation);
            oneRunImage=null;Changed(nameof(RunImageSummary));Changed(nameof(RunImageReference));
            return invocation;
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        {
            if (invocation is null && activeOperationId is { } id)
            { try { operations!.Release(id); } catch (IOException) { } activeOperationId = null; }
            Error = exception is ResourceBusyException ? exception.Message : "Не удалось запустить CLI."; Invalidate(); return null;
        }
        catch (OperationCanceledException)
        {
            if (invocation is null && activeOperationId is { } id)
            { try { operations!.Release(id); } catch (IOException) { } activeOperationId = null; }
            throw;
        }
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
        finally
        {
            StopTracking();
            if (activeOperationId is { } id && child.Completion.IsCompletedSuccessfully)
                try { operations!.Release(id, child.Completion.Result); }
                catch (IOException) { Error = "Не удалось обновить реестр завершённой операции. Выполните проверку восстановления."; }
            active = false; activeSnapshot = null; invocation = null; activeOperationId = null; readiness = null; RefreshChoices(false); AvailabilityChanged();
        }
    }
    private void Append(CliOutput line)
    {
        if (disposed) return;
        const string publication = "Report publication: published; project=";
        if (line.Stream == CliOutputStream.StandardError && line.IsTerminated && line.Text.StartsWith(publication, StringComparison.Ordinal) &&
            line.Text.IndexOf("; url=", publication.Length, StringComparison.Ordinal) is var marker && marker >= publication.Length)
        {
            var url = line.Text[(marker + 6)..];
            if (new V8Ci.Gui.Runs.ResultLinks().ResolveAllure(url, operationSecrets) is { } report)
            {
                AllureReport = report; Changed(nameof(AllureReport)); Changed(nameof(HasAllureReport)); Changed(nameof(AllureStatus));
                if (activeOperationId is { } id)
                    try { operations!.RecordAllure(id, url); }
                    catch (IOException) { Error = "Не удалось сохранить ссылку Allure в истории."; }
            }
        }
        if (Log.Count == 2000) Log.RemoveAt(0);
        Log.Add(new(DateTimeOffset.Now, line.Stream == CliOutputStream.StandardError ? "stderr" : "stdout", line.Text));
    }
    public async Task CancelAsync()
    {
        if (checking is not null) { Status = "Отмена…"; checking.Cancel(); return; }
        if (invocation is { CanCancel: true } child)
        {
            Status = "Отмена…"; await child.SendCancelAsync();
            if (activeOperationId is { } id) try { operations!.MarkCancelling(id); } catch (IOException) { Error = "Не удалось сохранить отметку отмены. Дождитесь завершения CLI."; }
        }
    }
    public void Dispose() { disposed = true; Unsubscribe(); if (operations is not null) operations.Changed -= AvailabilityChanged; checking?.Cancel(); StopTracking(); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
