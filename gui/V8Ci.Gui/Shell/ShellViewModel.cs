using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Shell;

public enum DirtySwitchChoice { Save, Discard, Cancel }

public sealed class ShellViewModel : INotifyPropertyChanged
{
    public string WindowTitle { get; } = "v8-ci " + typeof(ShellViewModel).Assembly.GetCustomAttribute<AssemblyInformationalVersionAttribute>()!.InformationalVersion;
    public string BrandTitle => WindowTitle;
    public IReadOnlyList<string> Sections { get; } = ["Запуск", "Проект", "Базы и профили", "Конвейер", "Тесты", "Docker", "Интеграции", "Политика хоста", "История"];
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
    public bool IsEmpty => !HasProject;
    private int selectedSection;
    public int SelectedSection { get => selectedSection; set { if (value < 0 || value >= Sections.Count) return; selectedSection = value; Changed(); Changed(nameof(SectionTitle)); } }
    public string SectionTitle => Sections[SelectedSection];
    private string? error;
    public string? Error { get => error; set { error = value; Changed(); } }

    private readonly SaveCoordinator saver;
    private bool isBusy;
    public bool IsBusy { get => isBusy; private set { isBusy = value; Changed(); Changed(nameof(CanSave)); Changed(nameof(CanReviewSave)); Changed(nameof(CanRestore)); } }
    public DocumentSet? Documents { get; private set; }
    public EnvironmentWorkspace? EnvironmentSettings { get; private set; }
    public PolicyWorkspace? PolicySettings => Documents?.HostPolicy;
    private readonly string? environmentRoot;
    private readonly string? policyRoot;
    public Func<PolicyDraft, Task<PolicyReviewChoice>> ReviewPolicy { get; set; } = _ => Task.FromResult(PolicyReviewChoice.SaveUntrusted);
    public Func<IReadOnlyList<string>, Task<bool>> ConfirmPlaintext { get; set; } = _ => Task.FromResult(false);
    private ConfigurationDocument? selectedDocument;
    public ConfigurationDocument? SelectedDocument { get => selectedDocument; set { selectedDocument = value; Changed(); } }
    public bool CanReviewSave => !IsBusy && Documents?.Documents.Any(d => d.IsDirty) == true && Documents.Documents.All(d => !d.IsDirty || (!d.IsReadOnly && d.IsSyntaxValid));
    public bool CanRestore => !IsBusy && Documents?.CanRestore == true;
    public SaveCoordinator SaveCoordinator => saver;
    public string DocumentStatus => Documents is null ? "" : Documents.HasUnresolvedWrites ? "Сохранение не завершено" : Documents.IsDirty ? "Есть несохранённые изменения" : "Изменения сохранены";
    public IReadOnlyList<string> FieldDiagnostics { get; private set; } = [];
    public bool CanSave => !IsBusy && Documents?.CanSave == true;
    public Func<DocumentSet, CancellationToken, Task<DirtySwitchChoice>> ResolveDirty { get; set; } = (_, _) => Task.FromResult(DirtySwitchChoice.Cancel);
    public Func<IReadOnlySet<string>> LockedPaths { get; set; } = () => new HashSet<string>();
    public ShellViewModel(SaveCoordinator? saver = null, string? environmentRoot = null, string? policyRoot = null)
    {
        this.environmentRoot = environmentRoot;
        this.policyRoot = policyRoot ?? (environmentRoot is null ? null : Path.Combine(environmentRoot, "policies"));
        this.saver = saver ?? new SaveCoordinator();
        ActiveBuilds.CollectionChanged += (_, _) => { Changed(nameof(VisibleBuilds)); Changed(nameof(ActiveBuildCount)); Changed(nameof(AllBuildsLabel)); };
    }

    public async Task<bool> SelectProjectAsync(ProjectIdentity project, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (selectedProject?.Id == project.Id) return true;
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
                var result = await saver.SaveAsync(Documents, LockedPaths(), ct);
                if (!result.Success) { Error = string.Join("\n", result.Diagnostics); return false; }
                if (Documents.IsDirty) { Error = "Черновик изменился во время сохранения."; return false; }
            }
            else if (Documents.HasUnresolvedWrites)
            {
                var result = await saver.RestoreAsync(Documents, LockedPaths(), ct);
                if (!result.Success) { Error = string.Join("\n", result.Diagnostics); return false; }
            }
        }
        var loaded = await DocumentSet.LoadAsync(project, ct);
        var environment = await EnvironmentWorkspace.LoadAsync(loaded, environmentRoot, ct);
        var policy = await PolicyWorkspace.LoadAsync(loaded, environment, policyRoot, ct);
        policy.Review = draft => ReviewPolicy(draft);
        if (selectedProject is { } previous)
            navigation[previous.Id] = new(SelectedSection, SelectedOperationId);
        if (Documents is not null) Documents.Changed -= DocumentsChanged;
        Documents = loaded;
        EnvironmentSettings = environment; Changed(nameof(EnvironmentSettings));
        Changed(nameof(PolicySettings));
        SelectedDocument = loaded.Get(loaded.ConfigurationPath);
        Documents.Changed += DocumentsChanged;
        selectedProject = project;
        var restored = navigation.GetValueOrDefault(project.Id);
        SelectedSection = restored?.Section ?? 0;
        SelectedOperationId = restored?.OperationId;
        UpdateBuildSelection();
        Error = null;
        Changed(nameof(SelectedProject)); Changed(nameof(RepositoryPath)); Changed(nameof(HasProject)); Changed(nameof(IsEmpty));
        Changed(nameof(SelectedOperationId));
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
        Changed(nameof(Documents)); Changed(nameof(CanSave)); Changed(nameof(CanReviewSave)); Changed(nameof(CanRestore)); Changed(nameof(DocumentStatus));
    }

    public async Task<bool> RestoreDocumentsAsync(CancellationToken ct)
    {
        if (IsBusy || Documents is null) return false;
        IsBusy = true;
        try
        {
            var result = await saver.RestoreAsync(Documents, LockedPaths(), ct);
            Error = result.Success ? null : string.Join("\n", result.Diagnostics);
            return result.Success;
        }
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
            var environment = await EnvironmentWorkspace.LoadAsync(loaded, environmentRoot, ct);
            var policy = await PolicyWorkspace.LoadAsync(loaded, environment, policyRoot, ct);
            policy.Review = draft => ReviewPolicy(draft);
            Documents.Changed -= DocumentsChanged;
            Documents = loaded;
            EnvironmentSettings = environment; Changed(nameof(EnvironmentSettings));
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
        IsBusy = true;
        try
        {
            if (!await ApprovePlaintextAsync()) return false;
            var result = await saver.SaveAsync(Documents, LockedPaths(), ct);
            Error = result.Success ? null : string.Join("\n", result.Diagnostics);
            return result.Success;
        }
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

    public Guid? SelectedOperationId { get; private set; }
    public async Task SelectBuildAsync(BuildCardViewModel build, CancellationToken ct)
    {
        if (!await SelectProjectAsync(build.Project, ct)) return;
        SelectedOperationId = build.OperationId;
        UpdateBuildSelection();
        SelectedSection = 0;
        Changed(nameof(SelectedOperationId));
    }

    private void UpdateBuildSelection()
    {
        foreach (var item in ActiveBuilds)
            item.IsSelected = item.Project.Id == SelectedProject?.Id && item.OperationId == SelectedOperationId;
    }

    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class BuildCardViewModel(ProjectIdentity project, Guid operationId, string pipeline, string state, string stage, string duration) : INotifyPropertyChanged
{
    private bool isSelected;
    public bool IsSelected { get => isSelected; internal set { isSelected = value; PropertyChanged?.Invoke(this, new(nameof(IsSelected))); PropertyChanged?.Invoke(this, new(nameof(SelectedCaption))); } }
    public string SelectedCaption => IsSelected ? "Выбрана" : "";
    public event PropertyChangedEventHandler? PropertyChanged;
    public ProjectIdentity Project { get; } = project;
    public Guid OperationId { get; } = operationId;
    public string Heading => $"{Project.Name} · {pipeline}";
    public string Detail => $"{state} · {stage} · {duration}";
    public string FullDescription => $"{Project.RepositoryPath}\n{Heading}\n{Detail}\n{OperationId}";
}
