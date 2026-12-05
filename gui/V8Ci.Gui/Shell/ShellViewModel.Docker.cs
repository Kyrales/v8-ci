using System.ComponentModel;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Views;
using V8Ci.Gui.Configuration;
using System.IO;

namespace V8Ci.Gui.Shell;

public sealed partial class ShellViewModel
{
    private readonly Dictionary<string, DockerViewModel> dockerModels = [];
    public DockerViewModel? DockerSettings { get; private set; }
    internal Dictionary<V8Ci.Gui.Servers.LocalProjectKey, LocalImageBuildSession> LocalImageBuilds { get; } = [];
    internal Dictionary<(V8Ci.Gui.Servers.LocalProjectKey Project, Guid Server), LocalImageBuildSession> LocalImageTransfers { get; } = [];
    internal HashSet<Guid> LocalImageOperations { get; } = [];
    private DocumentSet? boundDockerDocuments;
    private Task legacyBindingTask = Task.CompletedTask;
    public Task EnsureLegacyDockerAsync(CancellationToken ct)
    {
        if (Documents is null || EnvironmentSettings is null || ReferenceEquals(boundDockerDocuments, Documents) && DockerSettings is not null)
            return Task.CompletedTask;
        return legacyBindingTask.IsCompleted ? legacyBindingTask = BindDockerAsync(ct) : legacyBindingTask;
    }
    private async void LegacySectionSelected()
    {
        try { await EnsureLegacyDockerAsync(CancellationToken.None); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException)
        { Error = "Не удалось открыть Docker (Legacy): " + error.Message; }
    }
    private Task BindDockerIfVisibleAsync(CancellationToken ct)
    {
        boundDockerDocuments = null;
        if (SelectedSection == 5) return EnsureLegacyDockerAsync(ct);
        DockerSettings = null; Changed(nameof(DockerSettings));
        return Task.CompletedTask;
    }
    private async Task BindDockerAsync(CancellationToken ct)
    {
        if (Documents is null || EnvironmentSettings is null) return;
        var projectId = Documents.Project.Id; var settings = await ImageSettings.LoadAsync(Documents, ct);
        if (!dockerModels.TryGetValue(projectId, out var model))
        {
            model = new(Documents, EnvironmentSettings, settings, Operations,buildEnvironmentRoot:environmentRoot is null ? null : System.IO.Path.Combine(environmentRoot,"build-environments")); dockerModels[projectId] = model;
            model.PropertyChanged += DockerStateChanged;
            model.ResolveBeforeOperation = async token =>
            {
                if (SelectedProject?.Id != projectId) return false;
                if (Documents?.IsDirty != true) return Documents?.HasUnresolvedWrites != true;
                var choice = await ResolveDirty(Documents, token);
                return choice switch { DirtySwitchChoice.Save => await SaveDocumentsAsync(token), DirtySwitchChoice.Discard => await ReloadDocumentsAsync(token), _ => false };
            };
            model.SaveAfterSuccess = token => SelectedProject?.Id == projectId ? SaveDocumentsAsync(token) : Task.FromResult(false);
            model.RunTargetProfile = () => SelectedProject?.Id == projectId && Run is { IsDocker: true } run && !run.IsContinuing ? run.EffectiveProfileName : null;
            model.ConfirmImageApplication = message => ConfirmImageApplication(message);
        }
        else model.SetWorkspace(Documents, EnvironmentSettings, settings);
        DockerSettings = model; boundDockerDocuments = Documents; Changed(nameof(DockerSettings));
        model.RefreshTarget();
        if (Run is { InputsEditable: true } && LocalImages.Read(V8Ci.Gui.Servers.LocalProjectKey.From(Documents))?.Bindings.Count is not > 0) Run.DockerContext = model.Context;
    }
    private void DockerStateChanged(object? sender, PropertyChangedEventArgs args)
    {
        if (sender is DockerViewModel docker && ReferenceEquals(docker, DockerSettings) && docker.ProjectId == Documents?.Project.Id && args.PropertyName == nameof(DockerViewModel.Context) && Run is { InputsEditable: true }) Run.DockerContext = docker.Context;
        if (args.PropertyName is nameof(DockerViewModel.ActiveOperationId) or nameof(DockerViewModel.IsBusy) or nameof(DockerViewModel.Status)) UpdateOperationCards();
    }
}
