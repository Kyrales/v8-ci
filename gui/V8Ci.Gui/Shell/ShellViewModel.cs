using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Views;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Shell;

public enum DirtySwitchChoice { Save, Discard, Cancel }

public sealed partial class ShellViewModel : INotifyPropertyChanged
{
    public string WindowTitle { get; } = "v8-ci " + typeof(ShellViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    public string BrandTitle => "v8-ci";
    public const int ServersSection = 8;
    public IReadOnlyList<string> Sections { get; } = ["Запуск", "Проект", "Базы и профили", "Конвейер", "Тесты", "Docker (Legacy)", "Интеграции", "История", "Серверы"];
    public ObservableCollection<BuildCardViewModel> ActiveBuilds { get; } = [];
    public IEnumerable<BuildCardViewModel> VisibleBuilds => ActiveBuilds.Take(2);
    public int ActiveBuildCount => ActiveBuilds.Count;
    public string AllBuildsLabel => $"Все {ActiveBuildCount}";
    private ProjectIdentity? selectedProject;
    private readonly Dictionary<string, ProjectNavigation> navigation = new(StringComparer.Ordinal);
    private sealed record ProjectNavigation(int Section, Guid? OperationId);
    public ProjectIdentity? SelectedProject => selectedProject;
    public string RepositoryPath => selectedProject?.RepositoryPath ?? "Проект не выбран";
    public bool HasProject => selectedProject is not null;
    public bool IsEmpty => !HasProject && SelectedSection != ServersSection && !ShowRemoteRun && !ShowRemoteHistory;
    private int selectedSection;
    public int SelectedSection { get => selectedSection; set { if (value < 0 || value >= Sections.Count) return; selectedSection = value; Changed(); Changed(nameof(SectionTitle)); NotifyRemoteNavigation(); if (value == 5) LegacySectionSelected(); } }
    public string SectionTitle => SelectedSection == ServersSection ? ServersPageTitle : Sections[SelectedSection];
    private string? error;
    public string? Error { get => error; set { error = value; Changed(); } }

    private readonly SaveCoordinator saver;
    private readonly ProjectConfigurationPaths configurationPaths;
    public string ConfigurationPath => Documents?.ConfigurationPath ?? "";
    private bool isBusy;
    public bool IsBusy { get => isBusy; private set { isBusy = value; Changed(); Changed(nameof(CanSave)); Changed(nameof(CanReviewSave)); Changed(nameof(CanRestore)); Changed(nameof(CanImport)); } }
    public bool CanImport => !IsBusy && HasProject;
    public DocumentSet? Documents { get; private set; }
    public EnvironmentWorkspace? EnvironmentSettings { get; private set; }
    private readonly Dictionary<string, RunViewModel> runModels = new(StringComparer.Ordinal);
    private readonly List<RunViewModel> retainedRuns = [];
    // Observers await I/O and notify navigation: never keep a live collection enumerator across them.
    private RunViewModel[] AllRunModels => runModels.Values.Concat(retainedRuns).Distinct().ToArray();
    public RunViewModel? Run { get; private set; }
    public bool PrepareAdditionalRun()
    {
        if (IsBusy || Documents is null || EnvironmentSettings is null || Run is null || !Documents.CanExecute)
        { Error = "Для новой сборки нужны сохранённые настройки проекта."; return false; }
        if (Run.IsBusy) { Error = "Дождитесь завершения проверки параметров."; return false; }
        var previous = Run;
        if (previous.IsActive) retainedRuns.Add(previous);
        else { previous.PropertyChanged -= RunStateChanged; previous.Dispose(); }
        Run = new(Documents, EnvironmentSettings, previous.ExecutablePath, operations: Operations, localImages: LocalImages);
        Run.SelectedProfile = Run.Profiles.FirstOrDefault(profile => profile.Name == previous.SelectedProfile?.Name);
        Run.SelectedPipeline = previous.SelectedPipeline; Run.DockerContext = previous.DockerContext;
        Run.ConfirmUpdatedDockerImage = previous.ConfirmUpdatedDockerImage;
        Run.SaveUpdatedDockerImage = previous.SaveUpdatedDockerImage;
        Run.PropertyChanged += RunStateChanged; runModels[Documents.Project.Id] = Run;
        DockerSettings?.RefreshTarget();
        historicalDisplay?.Dispose(); historicalDisplay = null; SelectedOperationId = null;
        Changed(nameof(Run)); Changed(nameof(RunDisplay)); Changed(nameof(SelectedOperationId));
        UpdateBuildSelection(); SelectedSection = 0; return true;
    }
    private void BindRun()
    {
        if (Documents is null || EnvironmentSettings is null) return;
        if (!runModels.TryGetValue(Documents.Project.Id, out var model))
        {
            model = new RunViewModel(Documents, EnvironmentSettings, operations: Operations, localImages: LocalImages);
            model.PropertyChanged += RunStateChanged;
            runModels[Documents.Project.Id] = model;
        }
        else model.SetWorkspace(Documents, EnvironmentSettings);
        var projectId = Documents.Project.Id;
        model.ConfirmUpdatedDockerImage = message => ConfirmImageApplication(message);
        model.SaveUpdatedDockerImage = token => SelectedProject?.Id == projectId ? SaveDocumentsAsync(token) : Task.FromResult(false);
        Run = model; Changed(nameof(Run)); BindHistory();
    }
    private IReadOnlySet<string> CurrentLockedPaths() => LockedPaths().Concat(Operations.GetLockedPaths()).Concat(AllRunModels.SelectMany(model => model.ActiveLockedPaths)).ToHashSet(StringComparer.OrdinalIgnoreCase);
    public IReadOnlySet<string> GetLockedPaths() => CurrentLockedPaths();
    public PolicyWorkspace? PolicySettings => Documents?.HostPolicy;
    private readonly string? environmentRoot;
    private readonly string? policyRoot;
    private string? ImportRoot => environmentRoot is null ? null : Path.Combine(environmentRoot, "imports");
    private ImportDraft? preparedImport;
    private DocumentSet? importBase;
    private IReadOnlyDictionary<string, string>? importBaseHashes;
    public Func<PolicyDraft, Task<PolicyReviewChoice>> ReviewPolicy { get; set; } = _ => Task.FromResult(PolicyReviewChoice.SaveUntrusted);
    public Func<IReadOnlyList<string>, Task<bool>> ConfirmPlaintext { get; set; } = _ => Task.FromResult(false);
    public Func<string, Task<bool>> ConfirmImageApplication { get; set; } = _ => Task.FromResult(false);
    private ConfigurationDocument? selectedDocument;
    public ConfigurationDocument? SelectedDocument { get => selectedDocument; set { selectedDocument = value; Changed(); } }
    public bool CanReviewSave => !IsBusy && !OperationBlocksSave && Documents?.Documents.Any(d => d.IsDirty) == true && Documents.Documents.All(d => !d.IsDirty || (!d.IsReadOnly && d.IsSyntaxValid));
    public bool CanRestore => !IsBusy && !OperationBlocksSave && Documents?.CanRestore == true;
    public bool ShowRecoveryActions => Documents?.HasUnresolvedWrites == true || Documents?.CanRestore == true;
    public SaveCoordinator SaveCoordinator => saver;
    public string DocumentStatus => Documents is null ? "" : Documents.HasUnresolvedWrites ? "Сохранение не завершено" : Documents.IsDirty ? "Есть несохранённые изменения" : "Изменения сохранены";
    public IReadOnlyList<string> FieldDiagnostics { get; private set; } = [];
    public IReadOnlyList<string> ImportDiagnostics => Documents?.ImportGuard?.PendingLabels ?? [];
    public bool CanSave => !IsBusy && !OperationBlocksSave && Documents?.CanSave == true;
    public Func<DocumentSet, CancellationToken, Task<DirtySwitchChoice>> ResolveDirty { get; set; } = (_, _) => Task.FromResult(DirtySwitchChoice.Cancel);
    public Func<IReadOnlySet<string>> LockedPaths { get; set; } = () => new HashSet<string>();
    public V8Ci.Gui.Servers.LocalImageSettingsStore LocalImages { get; }
    public ShellViewModel(SaveCoordinator? saver = null, string? environmentRoot = null, string? policyRoot = null, OperationRegistry? operations = null,
        V8Ci.Gui.Servers.LocalImageSettingsStore? localImages = null)
    {
        this.environmentRoot = environmentRoot;
        LocalImages = localImages ?? new V8Ci.Gui.Servers.LocalImageSettingsStore(environmentRoot is null ? null : Path.Combine(environmentRoot, "local-images"));
        configurationPaths = new(environmentRoot);
        this.policyRoot = policyRoot ?? (environmentRoot is null ? null : Path.Combine(environmentRoot, "policies"));
        this.saver = saver ?? new SaveCoordinator();
        Operations = operations ?? new OperationRegistry(environmentRoot is null ? null : Path.Combine(environmentRoot, "operations"));
        Operations.Changed += OperationsChanged;
        UpdateOperationCards();
        ActiveBuilds.CollectionChanged += (_, _) => { Changed(nameof(VisibleBuilds)); Changed(nameof(ActiveBuildCount)); Changed(nameof(AllBuildsLabel)); };
    }

    public Task<bool> SelectProjectAsync(ProjectIdentity project, CancellationToken ct) => SelectProjectAsync(project, null, ct);

    public Task<bool> SelectConfigurationAsync(string configurationPath, CancellationToken ct)
    {
        if (SelectedProject is null) return Task.FromResult(false);
        if (Operations.Active.Any(record => record.Project.Id == SelectedProject.Id))
        { Error = "Дождитесь завершения операции перед сменой конфигурации."; return Task.FromResult(false); }
        return SelectProjectAsync(SelectedProject, configurationPath, ct);
    }

    private async Task<bool> SelectProjectAsync(ProjectIdentity project, string? configurationPath, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (selectedProject?.Id == project.Id && (configurationPath is null ||
            string.Equals(Path.GetFullPath(configurationPath), Documents?.ConfigurationPath, StringComparison.OrdinalIgnoreCase))) return true;
        if (IsBusy) return false;
        IsBusy = true;
        try
        {
        if (Documents?.IsDirty == true)
        {
            var choice = await ResolveDirty(Documents, ct);
            if (choice == DirtySwitchChoice.Cancel) return false;
            if (choice == DirtySwitchChoice.Save)
            {
                if (!await ApprovePlaintextAsync()) return false;
                var result = await saver.SaveAsync(Documents, CurrentLockedPaths(), ct);
                if (!result.Success) { Error = string.Join("\n", result.Diagnostics); return false; }
                if (Documents.IsDirty) { Error = "Черновик изменился во время сохранения."; return false; }
            }
            else if (Documents.HasUnresolvedWrites)
            {
                var result = await saver.RestoreAsync(Documents, CurrentLockedPaths(), ct);
                if (!result.Success) { Error = string.Join("\n", result.Diagnostics); return false; }
            }
        }
        var loaded = await DocumentSet.LoadAsync(project, configurationPath ?? configurationPaths.Get(project), ct);
        if (ImportRoot is not null) await ImportGuard.LoadExistingAsync(loaded, ct, ImportRoot, environmentRoot);
        var environment = await EnvironmentWorkspace.LoadAsync(loaded, environmentRoot, ct);
        var policy = await PolicyWorkspace.LoadAsync(loaded, environment, policyRoot, ct);
        policy.Review = draft => ReviewPolicy(draft);
        if (configurationPath is not null) configurationPaths.Set(project, loaded.ConfigurationPath);
        if (selectedProject is { } previous)
            navigation[previous.Id] = new(SelectedSection, SelectedOperationId);
        if (Documents is not null) Documents.Changed -= DocumentsChanged;
        Documents = loaded;
        EnvironmentSettings = environment; Changed(nameof(EnvironmentSettings));
        Changed(nameof(PolicySettings));
        SelectedDocument = loaded.Get(loaded.ConfigurationPath);
        Documents.Changed += DocumentsChanged;
        DisconnectForProjectChange();
        selectedProject = project;
        GitBranchName = null; Changed(nameof(GitBranchName)); Changed(nameof(HasGitBranch));
        await RefreshGitBranchAsync();
        BindRun();
        await BindDockerIfVisibleAsync(ct);
        await BindRecoveredAsync(ct);
        var restored = navigation.GetValueOrDefault(project.Id);
        SelectedSection = SelectedSection == 7 ? 7 : restored?.Section ?? 0;
        if (SelectedSection == 7 && History is { } history) await history.RefreshAsync(ct);
        SelectedOperationId = restored?.OperationId;
        Changed(nameof(RunDisplay));
        UpdateBuildSelection();
        Error = null;
        Changed(nameof(SelectedProject)); Changed(nameof(RepositoryPath)); Changed(nameof(HasProject)); NotifyRemoteNavigation();
        Changed(nameof(SelectedOperationId)); Changed(nameof(IsDockerOperationSelected)); Changed(nameof(IsRecoveredDockerSelected)); Changed(nameof(RecoveredDockerBlocksControls)); Changed(nameof(CanDetachRecoveredDocker)); Changed(nameof(RecoveredDockerMessage));
        DocumentsChanged(this, EventArgs.Empty);
        return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or InvalidOperationException)
        { Error = "Не удалось прочитать настройки проекта."; return false; }
        finally { IsBusy = false; }
    }

    private void DocumentsChanged(object? sender, EventArgs e)
    {
        if (Documents is not null && SelectedDocument is not null && !Documents.Documents.Contains(SelectedDocument))
            SelectedDocument = Documents.Get(Documents.ConfigurationPath);
        FieldDiagnostics = Documents is null ? [] : FieldValidation.Validate(Documents);
        Changed(nameof(FieldDiagnostics));
        Changed(nameof(ImportDiagnostics));
        Changed(nameof(Documents)); Changed(nameof(ConfigurationPath)); Changed(nameof(CanSave)); Changed(nameof(CanReviewSave)); Changed(nameof(CanRestore)); Changed(nameof(ShowRecoveryActions)); Changed(nameof(DocumentStatus));
    }

    public async Task<bool> RestoreDocumentsAsync(CancellationToken ct)
    {
        if (IsBusy || Documents is null) return false;
        IsBusy = true;
        try
        {
            var result = await saver.RestoreAsync(Documents, CurrentLockedPaths(), ct);
            Error = result.Success ? null : string.Join("\n", result.Diagnostics);
            return result.Success;
        }
        catch (IOException error) { Error = error.Message; return false; }
        finally { IsBusy = false; }
    }

    public async Task<bool> ReloadDocumentsAsync(CancellationToken ct)
    {
        if (IsBusy || Documents is null) return false;
        if (Documents.HasUnresolvedWrites) { Error = "Сначала завершите сохранение или восстановите исходные файлы."; return false; }
        IsBusy = true;
        try
        {
            var loaded = await DocumentSet.LoadAsync(Documents.Project, Documents.ConfigurationPath, ct);
            if (ImportRoot is not null) await ImportGuard.LoadExistingAsync(loaded, ct, ImportRoot, environmentRoot);
            var environment = await EnvironmentWorkspace.LoadAsync(loaded, environmentRoot, ct);
            var policy = await PolicyWorkspace.LoadAsync(loaded, environment, policyRoot, ct);
            policy.Review = draft => ReviewPolicy(draft);
            Documents.Changed -= DocumentsChanged;
            Documents = loaded;
            EnvironmentSettings = environment; Changed(nameof(EnvironmentSettings));
            BindRun();
            await BindDockerIfVisibleAsync(ct);
            Changed(nameof(PolicySettings));
            Documents.Changed += DocumentsChanged;
            SelectedDocument = loaded.Get(loaded.ConfigurationPath);
            DocumentsChanged(this, EventArgs.Empty);
            Error = null;
            return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException or System.Security.Cryptography.CryptographicException or System.Text.Json.JsonException or InvalidOperationException)
        { Error = "Не удалось перечитать настройки проекта."; return false; }
        finally { IsBusy = false; }
    }

    public async Task<bool> SaveDocumentsAsync(CancellationToken ct)
    {
        if (IsBusy || Documents is null) return false;
        if (OperationBlocksSave) { Error = "Файлы проекта заняты выполняющейся или неизвестной операцией."; return false; }
        IsBusy = true;
        try
        {
            if (!await ApprovePlaintextAsync()) return false;
            var result = await saver.SaveAsync(Documents, CurrentLockedPaths(), ct);
            Error = result.Success ? null : string.Join("\n", result.Diagnostics);
            return result.Success;
        }
        catch (IOException error) { Error = error.Message; return false; }
        finally { IsBusy = false; }
    }

    private async Task<bool> ApprovePlaintextAsync()
    {
        if (EnvironmentSettings is null) return true;
        var paths = EnvironmentSettings.PlaintextChangesRequiringConsent;
        if (paths.Count == 0) return true;
        if (!await ConfirmPlaintext(paths)) { Error = "Сохранение env-файла отменено."; return false; }
        EnvironmentSettings.AcceptPlaintextPaths(paths);
        return true;
    }

    public async Task<ImportDraft?> PrepareImportAsync(string source, ImportOptions options, CancellationToken ct)
    {
        if (IsBusy || Documents is null || SelectedProject is null) return null;
        IsBusy = true; preparedImport = null;
        try
        {
            if (Documents.IsDirty)
            {
                var choice = await ResolveDirty(Documents, ct);
                if (choice == DirtySwitchChoice.Cancel) return null;
                if (choice == DirtySwitchChoice.Save)
                {
                    if (!await ApprovePlaintextAsync()) return null;
                    var saved = await saver.SaveAsync(Documents, CurrentLockedPaths(), ct);
                    if (!saved.Success || Documents.IsDirty) { Error = string.Join("\n", saved.Diagnostics); return null; }
                }
                else
                {
                    if (Documents.HasUnresolvedWrites)
                    {
                        var restored = await saver.RestoreAsync(Documents, CurrentLockedPaths(), ct);
                        if (!restored.Success) { Error = string.Join("\n", restored.Diagnostics); return null; }
                    }
                    var clean = await DocumentSet.LoadAsync(SelectedProject, Documents.ConfigurationPath, ct);
                    await ReplaceImportDocumentsAsync(clean, ct);
                }
            }
            var draft = await new ProjectImport(ImportRoot, environmentRoot,environmentRoot is null ? null : Path.Combine(environmentRoot,"build-environments")).PrepareAsync(source, SelectedProject, Documents, ct, options);
            importBase = Documents;
            importBaseHashes = Documents.Documents.ToDictionary(file => file.Path, file => file.DraftHash, StringComparer.OrdinalIgnoreCase);
            preparedImport = draft; Error = null; return draft;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        { Error = "Не удалось подготовить копию настроек. Проверьте источник и сопоставления каталогов."; return null; }
        finally { IsBusy = false; }
    }

    public async Task<bool> ApplyImportAsync(ImportDraft draft, CancellationToken ct)
    {
        if (IsBusy || !ReferenceEquals(draft, preparedImport) || !ReferenceEquals(Documents, importBase) ||
            Documents is null || Documents.IsDirty || draft.Documents.Project != SelectedProject || importBaseHashes is null ||
            Documents.Documents.Count != importBaseHashes.Count || Documents.Documents.Any(file => !importBaseHashes.TryGetValue(file.Path, out var hash) || file.DraftHash != hash))
        { Error = "Проект или настройки изменились. Подготовьте копию повторно."; return false; }
        IsBusy = true;
        try
        {
            foreach (var snapshot in draft.SourceHashes)
            {
                var actual = await DocumentSet.ReadBytesAsync(snapshot.Key, ct);
                if ((actual is null ? null : ConfigurationDocument.Hash(actual)) != snapshot.Value)
                { Error = "Источник изменился. Подготовьте копию повторно."; return false; }
            }
            foreach (var document in Documents.Documents)
            {
                var actual = await DocumentSet.ReadBytesAsync(document.Path, ct);
                if ((actual is null ? null : ConfigurationDocument.Hash(actual)) != document.OriginalHash)
                { Error = "Файлы текущего проекта изменились. Перечитайте настройки перед копированием."; return false; }
            }
            await ReplaceImportDocumentsAsync(draft.Documents, ct);
            preparedImport = null; importBase = null; importBaseHashes = null;
            SelectedSection = 1; Error = null; return true;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        { Error = "Не удалось применить копию настроек."; return false; }
        finally { IsBusy = false; }
    }

    private async Task ReplaceImportDocumentsAsync(DocumentSet loaded, CancellationToken ct)
    {
        if (loaded.ImportGuard is null && ImportRoot is not null) await ImportGuard.LoadExistingAsync(loaded, ct, ImportRoot, environmentRoot);
        var environment = await EnvironmentWorkspace.LoadAsync(loaded, environmentRoot, ct);
        var policy = await PolicyWorkspace.LoadAsync(loaded, environment, policyRoot, ct);
        policy.Review = draft => ReviewPolicy(draft);
        if (Documents is not null) Documents.Changed -= DocumentsChanged;
        Documents = loaded; EnvironmentSettings = environment;
        BindRun();
        await BindDockerIfVisibleAsync(ct);
        SelectedDocument = loaded.Get(loaded.ConfigurationPath);
        loaded.Changed += DocumentsChanged;
        Changed(nameof(EnvironmentSettings)); Changed(nameof(PolicySettings));
        DocumentsChanged(this, EventArgs.Empty);
    }

    public Guid? SelectedOperationId { get; private set; }
    public bool IsDockerOperationSelected => Operations.Records.Any(record => record.Id == SelectedOperationId &&
        record.Project.Id == SelectedProject?.Id && record.Kind is OperationKind.DockerBuild or OperationKind.DockerPull or OperationKind.DockerPush or OperationKind.DockerUpdate);
    public bool IsRecoveredDockerSelected => IsDockerOperationSelected && DockerSettings?.DisplayOperationId != SelectedOperationId;
    public bool CanDetachRecoveredDocker => IsRecoveredDockerSelected && Operations.Records.Any(record => record.Id == SelectedOperationId && record.State == OperationState.Unknown);
    public bool RecoveredDockerBlocksControls => IsRecoveredDockerSelected && Operations.Records.Any(record => record.Id == SelectedOperationId && record.State is not (OperationState.Succeeded or OperationState.Failed or OperationState.Detached));
    public string RecoveredDockerMessage
    {
        get
        {
            if (!IsRecoveredDockerSelected) return "";
            var record = Operations.Records.First(record => record.Id == SelectedOperationId);
            if (record.State is OperationState.Succeeded or OperationState.Failed)
            {
                var status = record.Kind == OperationKind.DockerUpdate ? (record.State == OperationState.Failed ? "Обновление сервера завершилось ошибкой" : "Сервер обновлён") : record.State == OperationState.Failed ? "Сборка образа завершилась ошибкой" :
                    record.Kind == OperationKind.DockerPush ? "Образ отправлен в registry" : record.Kind == OperationKind.DockerPull ? "Образ получен" : "Образ собран";
                return $"{status} · код {record.ExitCode}\n{record.DockerImageReference}\n{record.DockerImageId}";
            }
            if (record.Kind == OperationKind.DockerUpdate) return $"Обновление сервера {record.Id}. Журнал и отмена этого процесса недоступны. Проверьте результат на сервере; удалённая операция могла продолжиться.";
            var message = $"Операция Docker {record.Id}. Журнал и отмена этого процесса недоступны. Проверьте состояние в Docker и registry.";
            if (record.ComponentBuild is not { } checkpoint) return message;
            return message + $"\nContext: {record.DockerContext}\nИтоговый тег: {checkpoint.TargetReference}\nКандидат: {checkpoint.CandidateReference}\nВременные файлы: {checkpoint.WorkspaceDirectory}\nОбраз автоматически не применяется. После проверки отвяжите неизвестную операцию в списке сборок; копии можно удалить в разделе Docker.";
        }
    }
    public async Task SelectBuildAsync(BuildCardViewModel build, CancellationToken ct)
    {
        if (!await SelectProjectAsync(build.Project, ct)) return;
        historicalDisplay?.Dispose(); historicalDisplay = null; Changed(nameof(RunDisplay));
        SelectedOperationId = build.OperationId;
        var selectedLiveDisplay = AllRunModels.FirstOrDefault(model => model.ActiveOperationId == build.OperationId);
        Changed(nameof(RunDisplay));
        var selectedRecord = Operations.Records.FirstOrDefault(record => record.Id == build.OperationId);
        var isDocker = selectedRecord?.Kind is OperationKind.DockerBuild or OperationKind.DockerPull or OperationKind.DockerPush or OperationKind.DockerUpdate;
        if (!isDocker && selectedLiveDisplay is null && Run?.ActiveOperationId != build.OperationId && selectedRecord is { } record)
            await Run!.ObserveRecoveredAsync(record, ct);
        UpdateBuildSelection();
        var currentPcBuild = selectedRecord?.ComponentBuild?.CandidateReference.StartsWith("v8-ci-current-pc:", StringComparison.Ordinal) == true;
        SelectedSection = isDocker ? currentPcBuild ? ServersSection : 5 : 0;
        if(currentPcBuild)OpenCurrentPcImages(operationId:build.OperationId);
        Changed(nameof(SelectedOperationId)); Changed(nameof(IsDockerOperationSelected)); Changed(nameof(IsRecoveredDockerSelected)); Changed(nameof(RecoveredDockerBlocksControls)); Changed(nameof(CanDetachRecoveredDocker)); Changed(nameof(RecoveredDockerMessage));
    }

    private void UpdateBuildSelection()
    {
        foreach (var item in ActiveBuilds)
            item.IsSelected = item.Project.Id == SelectedProject?.Id && item.OperationId == SelectedOperationId;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class BuildCardViewModel(ProjectIdentity project, Guid operationId, string pipeline, string state, string stage, string duration, string kindLabel = "CI", Guid? runId = null) : INotifyPropertyChanged
{
    public string KindLabel => kindLabel;
    internal void Update(string newState, string newStage, string newDuration, Guid? newRunId)
    { state = newState; stage = newStage; duration = newDuration; runId = newRunId; foreach (var name in new[] { nameof(Detail), nameof(FullDescription), nameof(ShortId), nameof(ShortIdCaption), nameof(RunIdText), nameof(CanCopyRunId) }) PropertyChanged?.Invoke(this, new(name)); }
    private bool isSelected;
    public bool IsSelected { get => isSelected; internal set { isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); PropertyChanged?.Invoke(this, new(nameof(SelectedCaption))); } }
    public string SelectedCaption => IsSelected ? "Выбрана" : "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public ProjectIdentity Project { get; } = project;
    public Guid OperationId { get; } = operationId;
    private Guid? DisplayId => kindLabel == "Docker" ? OperationId : runId;
    public string IdCaption => kindLabel == "Docker" ? "ID операции" : "ID сборки";
    public string ShortIdCaption => $"{IdCaption}: {ShortId}";
    public string CopyIdCaption => $"Копировать {IdCaption}";
    public bool CanCopyRunId => DisplayId is not null;
    public string RunIdText => DisplayId?.ToString() ?? "";
    public string ShortId => DisplayId?.ToString("N")[..8] ?? "ещё не получен";
    public string Heading => $"{Project.Name} · {pipeline}";
    public string Detail => $"{state} · {stage} · {duration}";
    public string FullDescription => $"{Project.RepositoryPath}\n{Heading}\n{Detail}\n{IdCaption}: {(CanCopyRunId ? RunIdText : "ещё не получен")}";
}
