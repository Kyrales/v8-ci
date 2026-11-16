using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Views;

public sealed partial class DockerViewModel : INotifyPropertyChanged, IDisposable
{
    private DocumentSet documents;
    private EnvironmentWorkspace environment;
    private ImageSettings settings;
    private readonly OperationRegistry registry;
    private readonly string? executable;
    private readonly Func<IReadOnlyDictionary<string, string>> inheritedEnvironment;
    private readonly IReadOnlyDictionary<string, string>? probeEnvironment;
    private readonly string? buildEnvironmentRoot;
    private DockerOperation? operation;
    private CancellationTokenSource? checking;
    private bool busy, refreshingProfiles;
    private string context = "", reference = "", variable = "CI_IMAGE", search = "";
    private bool applyAfterPull;
    private string candidateReference = "", observedProfileImage = "";
    private RunProfileChoice? profile;
    private DockerImage? selectedImage;
    public ObservableCollection<string> Contexts { get; } = [];
    public ObservableCollection<DockerImage> Images { get; } = [];
    public ObservableCollection<RunProfileChoice> Profiles { get; } = [];
    public ObservableCollection<RunLogLine> Log { get; } = [];
    public string ProjectId => documents.Project.Id;
    public IEnumerable<DockerImage> FilteredImages => Images.Where(image => search.Length == 0 || (image.Reference + " " + image.Id).Contains(search, StringComparison.OrdinalIgnoreCase));
    public string Search { get => search; set { search = value.Length <= 256 ? value : value[..256]; Changed(); Changed(nameof(FilteredImages)); } }
    public string Context { get => context; set { if (!InputsEditable || context == value || value is null) return; context = value; if (value.Length != 0 && !Contexts.Contains(value)) Contexts.Add(value); SetSetting(() => settings.Set("dockerContext", value)); selectedImage = null; Images.Clear(); Changed(); Changed(nameof(SelectedImage)); StateChanged(); } }
    public string Reference { get => SafeReference(reference.Length != 0 ? reference : HasBuildRecipe ? BuildReference : ""); set { if (!InputsEditable || reference == value) return; if (SafeReference(value) != value) { Error = "Имя образа содержит закрытое значение."; Changed(nameof(Error)); return; } reference = value; SetSetting(() => settings.Set("imageReference", value)); Changed(); StateChanged(); } }
    public string Variable { get => variable; set { if (!InputsEditable || variable == value) return; variable = value; SetSetting(() => settings.Set("envVariable", value)); Changed(); } }
    public bool ApplyAfterPull { get => applyAfterPull; set { if (!InputsEditable || applyAfterPull == value) return; applyAfterPull = value; SetSetting(() => settings.Set("applyAfterPull", value)); Changed(); } }
    public RunProfileChoice? SelectedProfile
    {
        get => profile;
        set { if (refreshingProfiles || !InputsEditable || profile == value) return; profile = value; SetSetting(() => { settings.ClearPendingBuildTarget(); settings.Set("profile", value?.Name); }); AdoptVariable(); LoadProfileReference(); Changed(); StateChanged(); }
    }
    public DockerImage? SelectedImage
    {
        get => selectedImage;
        set { if (!InputsEditable) return; selectedImage = value; if (value is not null) candidateReference = value.Reference; Changed(nameof(CandidateReference)); Changed(); StateChanged(); }
    }
    public string CandidateReference { get => SafeReference(candidateReference); set { if (!InputsEditable || SafeReference(value) != value) return; candidateReference = value; selectedImage = Images.FirstOrDefault(image => image.Reference == value && image.Context == context); Changed(); Changed(nameof(SelectedImage)); StateChanged(); } }
    public bool CanDownloadCandidate => InputsEditable && context.Length != 0 && CandidateReference.Length != 0 && !IsSecretVariable(variable);
    public string EnvironmentPath => environment.Source == EnvironmentSource.PlainFile ? environment.PlainPath! : "Защищённое окружение Windows";
    public string CurrentReference
    {
        get { try { return ResolvedProfileImage(TargetProfileName); } catch (Exception error) when (error is IOException or InvalidOperationException) { return "Окружение недоступно"; } }
    }
    private bool IsSecretVariable(string name) => SensitiveValuesCollector.IsSecretVariable(documents, environment, name);
    private string SafeReference(string value) => SensitiveValuesCollector.ContainsSecret(documents, environment, value) ||
        buildEnvironment is { } parameters && parameters.Current.Entries.Where(entry=>entry.Kind==EnvValueKind.SecretReference || IsBuildCredential(entry.Name))
            .Select(entry=>parameters.ReadValue(entry.Name)).Where(secret=>!string.IsNullOrEmpty(secret)).Any(secret=>value.Contains(secret!,StringComparison.Ordinal)) ? "" : value;
    private bool Blocked => registry.Diagnostic is not null || registry.Active.Any(record => record.Id != ActiveOperationId &&
        (record.Project.Id == documents.Project.Id || record.LockedPaths.Intersect(documents.Documents.Select(file => file.Path), StringComparer.OrdinalIgnoreCase).Any()));
    public bool IsBusy => busy || operation?.IsBusy == true || serverUpdate?.IsBusy == true;
    public Guid? ActiveOperationId => serverUpdate?.ActiveOperationId ?? componentOperation?.ActiveOperationId ?? operation?.ActiveOperationId;
    public Guid? DisplayOperationId { get; private set; }
    public bool InputsEditable => !IsBusy && !Blocked;
    public bool CanPull => InputsEditable && context.Length != 0 && Reference.Length != 0 && !IsSecretVariable(variable);
    public bool CanApply => InputsEditable && profile is not null && !IsSecretVariable(variable) && selectedImage is { } image && image.Reference == CandidateReference && image.Context == context;
    public bool CanCancel => IsBusy;
    public bool ImageReady { get; private set; }
    public bool EnvironmentApplied { get; private set; }
    public string Status { get; private set; } = "Не проверено";
    public string? Error { get; private set; }
    public Func<CancellationToken, Task<bool>> ResolveBeforeOperation { get; set; }
    public Func<CancellationToken, Task<bool>> SaveAfterSuccess { get; set; } = _ => Task.FromResult(false);

    public DockerViewModel(DocumentSet documents, EnvironmentWorkspace environment, ImageSettings settings, OperationRegistry registry, string? executable = null,
        Func<IReadOnlyDictionary<string, string>>? inheritedEnvironment = null, IReadOnlyDictionary<string, string>? probeEnvironment = null,string? buildEnvironmentRoot=null)
    {
        this.documents = documents; this.environment = environment; this.settings = settings; this.registry = registry; this.executable = executable; this.probeEnvironment = probeEnvironment;
        this.buildEnvironmentRoot=buildEnvironmentRoot;
        this.inheritedEnvironment = inheritedEnvironment ?? (() => System.Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
            .ToDictionary(entry => (string)entry.Key, entry => (string)entry.Value!, StringComparer.OrdinalIgnoreCase));
        ResolveBeforeOperation = _ => Task.FromResult(!this.documents.IsDirty && !this.documents.HasUnresolvedWrites);
        documents.Changed += DocumentsChanged; registry.Changed += StateChanged; LoadSettings();
    }
    public void SetWorkspace(DocumentSet next, EnvironmentWorkspace nextEnvironment, ImageSettings nextSettings)
    {
        documents.Changed -= DocumentsChanged; documents = next; environment = nextEnvironment; settings = nextSettings;
        documents.Changed += DocumentsChanged; LoadSettings();
    }
    private void LoadSettings()
    {
        buildEnvironment=null; reviewedPostPush = null; PostPushChanged();
        DiscoverComponentContexts();
        ResetScriptReview();
        Build = new DockerBuildForm(settings, () => InputsEditable, SafeReference, BuildSettingsChanged, () => RunnerSourceRequirements.Read(documents).RequiresEdt); Changed(nameof(Build));
        try { context = settings.Context; reference = settings.Reference; variable = settings.Variable; applyAfterPull = settings.ApplyAfterPull; RefreshProfiles(settings.Profile); variable = EffectiveImageVariable; Error = null; }
        catch (Exception error) when (error is IOException or InvalidOperationException or JsonException)
        { Error = "Проверьте файл .v8-ci/gui/docker.json."; }
        foreach (var name in new[] { nameof(Mode), nameof(BuildMethod), nameof(IsOwnMode), nameof(IsExistingMode), nameof(IsGeneratedMode), nameof(IsComponentsMode), nameof(IsReadyMode), nameof(IsScriptMode), nameof(IsControlledScript), nameof(IsLegacyScript), nameof(IsCustomScript), nameof(IsOnecLegacyScript), nameof(ScriptAdapterMethod), nameof(RecipeFileLabel), nameof(DockerfileDisplayPath), nameof(BuildParametersPath), nameof(Context), nameof(Reference), nameof(Variable), nameof(ApplyAfterPull), nameof(EnvironmentPath), nameof(CurrentReference), nameof(Error) }) Changed(name);
        if (context.Length != 0 && !Contexts.Contains(context)) Contexts.Add(context);
        Changed(nameof(Context));
        if (!IsBusy) LoadProfileReference();
        candidateReference = ""; selectedImage = null; Changed(nameof(CandidateReference)); Changed(nameof(SelectedImage));
        StateChanged();
    }
    private void RefreshProfiles(string? selected)
    {
        refreshingProfiles = true;
        try
        {
            Profiles.Clear(); var form = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
            string Type(string? name) => (name is null ? null : documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", name, "executor", "type"])) ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["executor", "type"]) ?? "";
            var defaultProfile = documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
            if (Type(defaultProfile) == "docker") Profiles.Add(new(null, "По умолчанию"));
            if (form.ReadValue(["profiles"]) is JsonObject profiles) foreach (var pair in profiles) if (Type(pair.Key) == "docker") Profiles.Add(new(pair.Key, pair.Key));
            profile = Profiles.FirstOrDefault(item => item.Name == selected) ?? Profiles.FirstOrDefault();
            Changed(nameof(SelectedProfile));
        }
        catch (InvalidOperationException) { profile = null; Changed(nameof(SelectedProfile)); }
        finally { refreshingProfiles = false; }
    }
    private void AdoptVariable()
    {
        var name = profile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
        var image = (name is null ? null : documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", name, "executor", "image"])) ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["executor", "image"]) ?? "";
        var match = Regex.Match(image, @"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z", RegexOptions.CultureInvariant);
        if (match.Success) Variable = match.Groups[1].Value;
    }
    private void LoadProfileReference()
    {
        try
        {
            var name = profile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
            var image = (name is null ? null : documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", name, "executor", "image"])) ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["executor", "image"]) ?? "";
            var match = Regex.Match(image, @"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z", RegexOptions.CultureInvariant);
            if (match.Success) { variable = match.Groups[1].Value; reference = IsSecretVariable(variable) ? "" : environment.ReadValue(variable) ?? settings.Reference; }
            else if (image.Length != 0) reference = image;
            if (settings.PendingBuildTarget(profile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"])) is { Length: > 0 } pending) reference = SafeReference(pending);
            observedProfileImage = CurrentReference;
            Changed(nameof(Variable)); Changed(nameof(Reference)); Changed(nameof(CurrentReference));
        }
        catch (InvalidOperationException) { /* Invalid YAML is already reported by the editor. */ }
    }
    private void SetSetting(Action action)
    { try { action(); Error = null; } catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or JsonException) { Error = "Не удалось изменить настройки Docker."; } Changed(nameof(Error)); }
    private void DocumentsChanged(object? sender, EventArgs args) { if (!IsBusy) { RefreshProfiles(profile?.Name); if (CurrentReference != observedProfileImage) LoadProfileReference(); } Build?.RefreshSourceRequirements(); Changed(nameof(DockerfilePreview)); Changed(nameof(CurrentReference)); Changed(nameof(EnvironmentPath)); StateChanged(); }
    private async Task<OperationSnapshot> OwnerAsync()
    {
        var inherited = inheritedEnvironment(); var values = await environment.CreateSnapshotAsync(inherited);
        var tool = executable ?? DockerRuntime.LocateExecutable(inherited);
        return new(Guid.NewGuid(), documents.Project, OperationKind.Plan, tool, [], documents.Project.RepositoryPath, values,
            documents.Documents.Select(file => file.Path).ToArray(), SensitiveValuesCollector.Collect(documents, environment, values),
            documents.Documents.ToDictionary(file => file.Path, file => file.OriginalHash, StringComparer.OrdinalIgnoreCase));
    }
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (!InputsEditable) return; busy = true; checking = CancellationTokenSource.CreateLinkedTokenSource(ct); Error = null; StateChanged();
        try
        {
            var owner = await OwnerAsync(); var client = new DockerClient(owner.Executable, owner, probeEnvironment);
            var contexts = await client.ListContextsAsync(checking.Token); Contexts.Clear(); foreach (var item in contexts) Contexts.Add(item);
            Changed(nameof(Context));
            if (context.Length == 0)
            {
                context = await client.CurrentContextAsync(checking.Token);
                if (!Contexts.Contains(context)) Contexts.Add(context);
                Changed(nameof(Context));
            }
            var images = await client.ListImagesAsync(context, checking.Token); Images.Clear(); foreach (var item in images) Images.Add(item);
            selectedImage = Images.FirstOrDefault(image => image.Reference == candidateReference); Changed(nameof(SelectedImage));
            ImageReady = Images.Any(image => image.Reference == Reference);
            Status = ImageReady ? "Образ доступен локально" : Reference.Length == 0 ? "Выберите образ или настройте сборку" : "Образ отсутствует локально · соберите или скачайте из registry";
            Changed(nameof(FilteredImages));
        }
        catch (OperationCanceledException) { Status = "Проверка отменена"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or TimeoutException or KeyNotFoundException)
        { Error = "Не удалось прочитать образы. Проверьте Docker Desktop и context."; }
        finally { checking.Dispose(); checking = null; busy = false; StateChanged(); }
    }
    public async Task<bool> ApplySelectedAsync(CancellationToken ct)
    {
        if (!CanApply) return false; var selected = selectedImage!; busy = true; checking = CancellationTokenSource.CreateLinkedTokenSource(ct); Error = null; StateChanged();
        try
        {
            var owner = await OwnerAsync(); var drafts = documents.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
            var current = await new DockerClient(owner.Executable, owner, probeEnvironment).InspectAsync(context, selected.Reference, checking.Token);
            if (current != selected) throw new IOException("Образ или Docker context изменился.");
            if (!await ConfirmApplyAsync(current.Reference)) { Status = "Применение отменено"; return false; }
            if (documents.Documents.Any(file => !drafts.TryGetValue(file.Path, out var hash) || hash != file.DraftHash) ||
                !await ReadinessService.FilesMatchAsync(owner, checking.Token)) throw new IOException("Настройки изменились во время выбора образа.");
            new ImageApplication(environment, profile?.Name, settings).PrepareApply(documents, variable, current);
            reference = current.Reference; Changed(nameof(Reference));
            Status = "Образ выбран · сохраните настройки"; return true;
        }
        catch (OperationCanceledException) { Status = "Применение отменено"; return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or TimeoutException or KeyNotFoundException)
        { Error = "Не удалось применить образ. Проверьте профиль, окружение и Docker context."; return false; }
        finally { checking.Dispose(); checking = null; busy = false; StateChanged(); }
    }
    public bool CanPush => CanPull && DockerOperation.IsPushReference(Reference);
    public async Task<bool> PushAsync(CancellationToken ct)
    {
        if (!CanPush) return false;
        busy = true; checking = CancellationTokenSource.CreateLinkedTokenSource(ct); Error = null;
        Status = "Подготовка отправки"; StateChanged();
        var published = false;
        try
        {
            if (!await ResolveBeforeOperation(checking.Token)) { Status = "Отправка отменена"; return false; }
            checking.Token.ThrowIfCancellationRequested();
            var owner = await OwnerAsync(); var targetContext = context; var targetReference = Reference;
            var postPush = await PreparePostPushAsync(targetReference, checking.Token);
            var publishedImage = await new DockerClient(owner.Executable, owner, probeEnvironment).InspectAsync(targetContext, targetReference, checking.Token);
            operation ??= new(owner.Executable, registry, probeEnvironment);
            operation.Changed -= StateChanged; operation.Changed += StateChanged;
            operation.Output -= Append; operation.Output += Append;
            ClearOperationLog(); Status = "Отправка образа в registry"; StateChanged();
            var result = await operation.PushAsync(owner, targetContext, targetReference, checking.Token);
            Status = result.Succeeded ? "Образ отправлен в registry" : result.Uncertain ? "Отправка не подтверждена · проверьте журнал и registry" : "Образ не отправлен";
            if (!result.Succeeded) Error = result.FailureMessage ?? (!result.Uncertain && result.ExitCode is not null and not 0
                ? "Registry отклонил доступ. Выполните docker login " + targetReference.Split('/')[0] + " и проверьте право на публикацию. Затем повторите отправку; пересборка не нужна."
                : "Проверьте локальный образ, доступ к registry и docker login. Подробности в журнале.");
            published = result.Succeeded;
            if (published && result.Image?.Id != publishedImage.Id) throw new IOException("Образ изменился перед публикацией; обновление сервера остановлено.");
            if (published && postPush is not null) return await UpdateServerAfterPushAsync(owner, postPush, publishedImage.Id, checking.Token);
            return result.Succeeded;
        }
        catch (OperationCanceledException) { Status = published ? "Образ отправлен · обновление сервера отменено или не подтверждено" : "Отправка отменена"; return false; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or TimeoutException or KeyNotFoundException)
        { Status = published ? "Образ отправлен · обновление сервера не выполнено" : "Образ не отправлен"; Error = "Проверьте настройки Docker и обновления сервера. Подробности в журнале."; Append(new(CliOutputStream.StandardError, SafeReference(error.Message))); return false; }
        finally { checking.Dispose(); checking = null; busy = false; StateChanged(); }
    }
    public Task<bool> PullAsync(CancellationToken ct) => CanPull ? PullCoreAsync(Reference, ct) : Task.FromResult(false);
    public Task<bool> DownloadCandidateAsync(CancellationToken ct) => CanDownloadCandidate ? PullCoreAsync(CandidateReference, ct) : Task.FromResult(false);
    private async Task<bool> PullCoreAsync(string targetReference, CancellationToken ct)
    {
        if (!InputsEditable) return false; busy = true; checking = CancellationTokenSource.CreateLinkedTokenSource(ct); ImageReady = false; EnvironmentApplied = false; Error = null; Status = "Подготовка обновления"; StateChanged();
        try
        {
            if (!await ResolveBeforeOperation(checking.Token)) { Status = "Обновление отменено"; return false; }
            checking.Token.ThrowIfCancellationRequested();
            var owner = await OwnerAsync(); var source = documents; var sourceEnvironment = environment; var sourceDrafts = documents.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
            var targetProfile = profile?.Name; var targetVariable = variable; var autoApply = true; var targetContext = context;
            operation ??= new(owner.Executable, registry, probeEnvironment); operation.Changed -= StateChanged; operation.Changed += StateChanged; operation.Output -= Append; operation.Output += Append;
            ClearOperationLog(); Status = "Получение образа"; StateChanged();
            var result = await operation.PullAsync(owner, targetContext, targetReference, checking.Token);
            if (!result.Succeeded || result.Image is null) { Status = result.Uncertain ? "Статус обновления неизвестен · проверьте Docker" : "Обновление отменено"; return false; }
            selectedImage = result.Image; candidateReference = result.Image.Reference; Changed(nameof(CandidateReference)); ImageReady = true; Status = "Образ готов"; Changed(nameof(SelectedImage));
            if (autoApply)
            {
                if (!await ConfirmApplyAsync(result.Image.Reference)) { Status = "Образ готов, настройки не применены"; return true; }
                if (!ReferenceEquals(source, documents) || !ReferenceEquals(sourceEnvironment, environment) ||
                    source.Documents.Any(file => !sourceDrafts.TryGetValue(file.Path, out var hash) || hash != file.DraftHash) ||
                    !await ReadinessService.FilesMatchAsync(owner, checking.Token))
                { Status = "Образ готов, настройки не применены"; return true; }
                new ImageApplication(environment, targetProfile, settings).PrepareApply(documents, targetVariable, result.Image);
                reference = result.Image.Reference; Changed(nameof(Reference));
                EnvironmentApplied = await SaveAfterSuccess(checking.Token);
                Status = EnvironmentApplied ? "Образ готов, настройки сохранены" : "Образ готов · настройки не сохранены; нажмите «Сохранить»";
            }
            return true;
        }
        catch (OperationCanceledException) { Status = ImageReady ? "Образ готов, настройки не применены" : "Обновление отменено"; return ImageReady; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException or ArgumentException or TimeoutException or KeyNotFoundException)
        { Status = ImageReady ? "Образ готов, настройки не применены" : "Обновление не выполнено"; Error = "Проверьте настройки Docker и окружение проекта."; return ImageReady; }
        finally { checking.Dispose(); checking = null; busy = false; StateChanged(); }
    }
    private void Append(CliOutput line) { if (Log.Count == 2000) Log.RemoveAt(0); Log.Add(new(DateTimeOffset.Now, line.Stream == CliOutputStream.StandardError ? "stderr" : "stdout", line.Text)); }
    public async Task CancelAsync() { checking?.Cancel(); if (serverUpdate is not null) await serverUpdate.CancelAsync(); if (componentOperation is not null) await componentOperation.CancelAsync(); if (operation is not null) await operation.CancelAsync(); }
    public async Task WaitForIdleAsync() { while (busy) await Task.Delay(25); if (serverUpdate is not null) await serverUpdate.WaitForIdleAsync(); if (componentOperation is not null) await componentOperation.WaitForIdleAsync(); if (operation is not null) await operation.WaitForIdleAsync(); }
    private void StateChanged()
    { if (ActiveOperationId is { } id) DisplayOperationId = id;
      DiscoverComponentContexts(); RefreshTarget(); foreach (var name in new[] { nameof(DisplayOperationId), nameof(CanOpenPreparedContext), nameof(CanClearPreparedContext), nameof(CanBuild), nameof(CanGenerate), nameof(IsBusy), nameof(ActiveOperationId), nameof(InputsEditable), nameof(CanPull), nameof(CanPush), nameof(CanApply), nameof(CanDownloadCandidate), nameof(HasBuildRecipe), nameof(BuildTargetMatches), nameof(BuildUnavailableReason), nameof(CanConfigureBuild), nameof(NeedsBuildSetup), nameof(Reference), nameof(CanCancel), nameof(Status), nameof(Error), nameof(ImageReady), nameof(EnvironmentApplied), nameof(CurrentReference) }) Changed(name); }
    private void ClearOperationLog() { DisplayOperationId = null; Log.Clear(); }
    public void Dispose() { serverUpdate?.Dispose(); documents.Changed -= DocumentsChanged; registry.Changed -= StateChanged; if (componentOperation is not null) { componentOperation.Changed -= ComponentOperationChanged; componentOperation.Output -= Append; componentOperation.Dispose(); } if (operation is not null) { operation.Changed -= StateChanged; operation.Output -= Append; operation.Dispose(); } }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
