using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Reflection;
using System.Runtime.CompilerServices;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Shell;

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

    public ShellViewModel()
    {
        ActiveBuilds.CollectionChanged += (_, _) => { Changed(nameof(VisibleBuilds)); Changed(nameof(ActiveBuildCount)); Changed(nameof(AllBuildsLabel)); };
    }

    public Task<bool> SelectProjectAsync(ProjectIdentity project, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (selectedProject?.Id == project.Id) return Task.FromResult(true);
        if (selectedProject is { } previous)
            navigation[previous.Id] = new(SelectedSection, SelectedOperationId);
        selectedProject = project;
        var restored = navigation.GetValueOrDefault(project.Id);
        SelectedSection = restored?.Section ?? 0;
        SelectedOperationId = restored?.OperationId;
        UpdateBuildSelection();
        Error = null;
        Changed(nameof(SelectedProject)); Changed(nameof(RepositoryPath)); Changed(nameof(HasProject)); Changed(nameof(IsEmpty));
        Changed(nameof(SelectedOperationId));
        return Task.FromResult(true);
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
