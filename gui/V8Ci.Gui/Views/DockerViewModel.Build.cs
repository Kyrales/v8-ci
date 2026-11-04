using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Views;

public sealed partial class DockerViewModel
{
    public DockerBuildForm Build { get; private set; } = null!;
    public string Mode { get { try { return settings.Read()["mode"]?.GetValue<string>() ?? "ready"; } catch (Exception error) when (error is IOException or JsonException or InvalidOperationException) { return "ready"; } }
        set { if (!InputsEditable || value is not ("ready" or "generated" or "dockerfile" or "script" or "components")) return; SetSetting(() => { settings.Set("mode", value); if (value != "ready") settings.Set("buildMethod", value); }); Changed(); Changed(nameof(BuildMethod)); Changed(nameof(IsReadyMode)); Changed(nameof(IsGeneratedMode)); Changed(nameof(IsComponentsMode)); Changed(nameof(IsExistingMode)); Changed(nameof(IsOwnMode)); Changed(nameof(IsScriptMode)); Changed(nameof(IsControlledScript)); Changed(nameof(IsLegacyScript)); Changed(nameof(IsCustomScript)); Changed(nameof(IsOnecLegacyScript)); BuildSettingsChanged(); } }
    public IReadOnlyList<DockerBuildMethodChoice> BuildMethods { get; } = [new("components", "Из образов компонентов"), new("generated", "Шаблон GUI"), new("dockerfile", "Существующий Dockerfile"), new("script","Скрипт сборки")];
    public string BuildMethod { get => Mode != "ready" ? Mode : settings.Read()["buildMethod"]?.GetValue<string>() ?? "generated"; set => Mode = value; }
    public bool HasBuildRecipe => Mode != "ready" || settings.Read()["buildMethod"] is not null;
    public bool IsOwnMode => HasBuildRecipe;
    public bool CanConfigureBuild => InputsEditable;
    public bool NeedsBuildSetup => !HasBuildRecipe || !BuildTargetMatches;
    public bool BuildTargetMatches => !HasBuildRecipe || reference.Length == 0 || string.Equals(BuildReference, Reference, StringComparison.Ordinal);
    public string BuildUnavailableReason => !HasBuildRecipe ? "Для этого образа ещё нет параметров сборки." : !BuildTargetMatches ? "Параметры сборки сохранены для другого образа: " + BuildReference : IsLegacyScript && !scriptTrusted ? "Просмотрите скрипт и подтвердите доверие." : "";
    public void ConfirmBuildTarget()
    {
        if (!CanConfigureBuild) return;
        try
        {
            var target = new RecipeBuilder().Reference(Build.Snapshot(context, BuildMethod, resolveSources: false));
            if (SafeReference(target) != target) throw new InvalidOperationException("Имя образа содержит закрытое значение.");
            Mode = BuildMethod;
            settings.ConfirmBuildTarget(profile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]), target);
            Error = null;
            reference = target; Changed(nameof(Reference)); StateChanged();
        }
        catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or JsonException)
        { Error = "Проверьте имя образа в параметрах сборки."; Changed(nameof(Error)); }
    }
    public void UseSavedBuildForCurrentImage()
    {
        if (!CanConfigureBuild || !HasBuildRecipe || reference.Length == 0) return;
        var target = Reference; var slash = target.LastIndexOf('/'); var colon = target.LastIndexOf(':');
        if (target.Contains('@') || colon <= slash) { Error = "Для сборки укажите имя образа с тегом."; Changed(nameof(Error)); return; }
        foreach (var field in Build.Identity)
            if (field.Key == "registry") field.Value = slash >= 0 ? target[..slash] : "";
            else if (field.Key == "repository") field.Value = target[(slash + 1)..colon];
            else if (field.Key == "tag") field.Value = target[(colon + 1)..];
        BuildSettingsChanged();
    }
    public bool IsComponentsMode => BuildMethod == "components";
    public bool IsScriptMode => BuildMethod == "script";
    public bool IsControlledScript => IsScriptMode && ScriptAdapterMethod == "controlled";
    public bool IsLegacyScript => IsScriptMode && ScriptAdapterMethod is "legacy" or "custom";
    public bool IsCustomScript => IsScriptMode && ScriptAdapterMethod == "custom";
    public bool IsOnecLegacyScript => IsScriptMode && ScriptAdapterMethod == "legacy";
    public IReadOnlyList<DockerBuildMethodChoice> ScriptAdapters { get; } = [new("controlled","Рецепт onec-images"),new("legacy","Внешний onec-images"),new("custom","Произвольный скрипт")];
    public string ScriptAdapterMethod { get => settings.Read()["script"]?["adapter"]?.GetValue<string>() ?? "controlled"; set { if (!InputsEditable || value is not ("controlled" or "legacy" or "custom")) return; SetSetting(()=>settings.Set("script.adapter",value)); Changed(); Changed(nameof(IsControlledScript)); Changed(nameof(IsLegacyScript)); Changed(nameof(IsCustomScript)); Changed(nameof(IsOnecLegacyScript)); BuildSettingsChanged(); StateChanged(); } }
    public bool IsExistingMode => BuildMethod == "dockerfile";
    public bool IsReadyMode => Mode == "ready";
    public bool IsGeneratedMode => BuildMethod == "generated";
    public string BuildReference { get { try { var value = new RecipeBuilder().Reference(Build.Snapshot(context, BuildMethod, resolveSources: false)); return SafeReference(value).Length == 0 ? "[скрыто]" : value; } catch (Exception error) when (error is ArgumentException or InvalidOperationException or IOException or JsonException) { return "Проверьте имя образа"; } } }
    public string RecipePath => Path.Combine(documents.Project.RepositoryPath, ".v8-ci", "docker");
    public string RecipeFileLabel => IsLegacyScript ? "Скрипт" : "Dockerfile";
    public string DockerfileDisplayPath => IsLegacyScript ? Build.ScriptFields.Single(item=>item.Key=="script.path").Value :
        IsControlledScript ? Path.Combine(Build.ScriptFields.Single(item=>item.Key=="script.repository").Value,"src","ci","Dockerfile") :
        IsExistingMode ? Build.RecipePaths[0].Value : ".v8-ci/docker/Dockerfile";
    public string BuildParametersPath => IsLegacyScript ? Build.ScriptFields.Single(item=>item.Key=="buildEnvPath").Value :
        IsExistingMode || IsControlledScript || IsComponentsMode ? ".v8-ci/gui/docker.json" : ".v8-ci/docker/build.env";
    private readonly System.Collections.ObjectModel.ObservableCollection<string> preparedContexts = [];
    private System.Collections.ObjectModel.ReadOnlyObservableCollection<string>? preparedContextsView;
    public System.Collections.ObjectModel.ReadOnlyObservableCollection<string> PreparedContexts => preparedContextsView ??= new(preparedContexts);
    public bool HasPreparedContexts => preparedContexts.Count != 0;
    private void DiscoverComponentContexts()
    {
        foreach (var missing in preparedContexts.Where(path => !Directory.Exists(path)).ToArray()) preparedContexts.Remove(missing);
        if (preparedContextPath is not null && !preparedContexts.Contains(preparedContextPath))
        { preparedContextPath = null; Changed(nameof(PreparedContextPath)); }
        foreach (var record in registry.Records.Where(record => record.Project.Id == documents.Project.Id && record.ComponentBuild is not null).OrderBy(record => record.CreatedAt))
        {
            var path = record.ComponentBuild!.WorkspaceDirectory;
            if (Directory.Exists(path) && !preparedContexts.Contains(path)) preparedContexts.Add(path);
        }
        if (preparedContextPath is null && preparedContexts.Count != 0)
        { preparedContextPath = preparedContexts.Last(); Changed(nameof(PreparedContextPath)); }
        Changed(nameof(HasPreparedContexts));
    }
    private string? preparedContextPath;
    public string? PreparedContextPath
    {
        get => preparedContextPath;
        set { if (IsBusy || value is not null && !preparedContexts.Contains(value)) return; preparedContextPath = value; Changed(); StateChanged(); }
    }
    public bool CanClearPreparedContext => !IsBusy && preparedContextPath is { } path && preparedContexts.Contains(path) && Directory.Exists(path) &&
        registry.CanUseProject(documents.Project) && !registry.GetLockedPaths().Any(locked => locked.Equals(path, StringComparison.OrdinalIgnoreCase) || locked.StartsWith(path + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase));
    public bool CanOpenPreparedContext => preparedContextPath is { } path && Directory.Exists(path);
    public async Task ClearPreparedContextAsync(CancellationToken ct)
    {
        if (!CanClearPreparedContext || preparedContextPath is not { } path) return;
        busy = true; checking = CancellationTokenSource.CreateLinkedTokenSource(ct); Error = null; StateChanged();
        try
        {
            await BuildContext.ClearPreparedAsync(path, registry.GetLockedPaths(), checking.Token);
            preparedContexts.Remove(path); preparedContextPath = preparedContexts.LastOrDefault(); Changed(nameof(PreparedContextPath));
            Status = "Копии файлов контекста удалены";
        }
        catch (OperationCanceledException) { Status = "Очистка контекста остановлена"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
        { Error = "Контекст не удалён. Проверьте состояние операции и каталог."; }
        finally { checking.Dispose(); checking = null; busy = false; StateChanged(); }
    }
    public string DockerfilePreview
    {
        get { try { if (IsComponentsMode) { var build = Build.Snapshot(context, BuildMethod); var recipe = new ComponentImageRecipe().Generate(build, build.ComponentPlatformImage, build.ComponentEdtImage)["Dockerfile"]; return SafeReference(recipe) == recipe ? recipe : "[скрыто]"; } var path = IsExistingMode ? Path.GetFullPath(Build.RecipePaths[0].Value, documents.Project.RepositoryPath) : Path.Combine(RecipePath, "Dockerfile"); var text = documents.Get(path).Draft; return SafeReference(text) == text ? text : "[скрыто]"; } catch (Exception error) when (error is KeyNotFoundException or IOException or ArgumentException or InvalidOperationException or JsonException) { return ""; } }
    }
    public bool CanGenerate => InputsEditable && IsGeneratedMode;
    public bool CanBuild => InputsEditable && HasBuildRecipe && BuildTargetMatches && context.Length != 0 && !IsSecretVariable(variable) && (!IsLegacyScript || scriptTrusted);
    private void BuildSettingsChanged() { ResetScriptReview(); StateChanged(); Changed(nameof(Reference)); Changed(nameof(BuildReference)); Changed(nameof(CanPull)); Changed(nameof(CanPush)); Changed(nameof(CanBuild)); Changed(nameof(CanGenerate)); Changed(nameof(DockerfilePreview)); Changed(nameof(DockerfileDisplayPath)); Changed(nameof(BuildParametersPath)); Changed(nameof(RecipeFileLabel)); }
    public async Task LoadExistingRecipeAsync(CancellationToken ct)
    {
        if (!InputsEditable || !IsExistingMode) return;
        busy = true; checking = CancellationTokenSource.CreateLinkedTokenSource(ct); Error = null; StateChanged();
        try
        {
            var source = documents; var build = Build.Snapshot(context, BuildMethod);
            foreach (var pair in new[] { (build.DockerfilePath, Configuration.DocumentRole.Dockerfile), (build.DockerignorePath, Configuration.DocumentRole.DockerBuildFile) })
            {
                if (pair.Item1.Length == 0 && pair.Item2 == Configuration.DocumentRole.DockerBuildFile) continue;
                var file = await source.AddDocumentAsync(Path.GetFullPath(pair.Item1, source.Project.RepositoryPath), pair.Item2, checking.Token);
                if (file.Role != pair.Item2 || file.OriginalHash is null) throw new IOException("Файл рецепта не найден или занят другим документом.");
            }
            if (ReferenceEquals(source, documents)) { Changed(nameof(DockerfilePreview)); Status = "Dockerfile подключён"; }
        }
        catch (OperationCanceledException) { Status = "Подключение отменено"; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        { Error = "Проверьте пути Dockerfile и .dockerignore."; }
        finally { checking.Dispose(); checking = null; busy = false; StateChanged(); }
    }
    private Dictionary<string, string> ExistingRecipe(DockerBuildSettings build)
    {
        var result = new Dictionary<string, string>();
        foreach (var pair in new[] { (build.DockerfilePath, "Dockerfile", Configuration.DocumentRole.Dockerfile), (build.DockerignorePath, ".dockerignore", Configuration.DocumentRole.DockerBuildFile) })
        {
            if (pair.Item1.Length == 0 && pair.Item2 == ".dockerignore") continue;
            var document = documents.Get(Path.GetFullPath(pair.Item1, documents.Project.RepositoryPath));
            if (document.Role != pair.Item3 || document.OriginalHash is null || document.IsDirty || document.HasExternalChange) throw new IOException("Подключите и сохраните выбранный рецепт.");
            result[pair.Item2] = document.Draft;
        }
        return result;
    }
    public async Task GenerateAsync(CancellationToken ct)
    {
        if (!CanGenerate) return;
        busy = true; Error = null; StateChanged();
        try
        {
            var snapshot = Build.Snapshot(context); var builder = new RecipeBuilder();
            if (builder.Generate(documents.Project, snapshot).Values.Any(text => SensitiveValuesCollector.ContainsSecret(documents, environment, text)))
                throw new InvalidOperationException("Рецепт содержит закрытое значение.");
            await builder.PrepareDraftsAsync(documents, snapshot, ct);
            Changed(nameof(DockerfilePreview)); Status = "Файлы сборки подготовлены · просмотрите изменения и сохраните";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        { Error = "Проверьте параметры шаблона и файлы рецепта."; }
        finally { busy = false; StateChanged(); }
    }
    public async Task<bool> BuildAsync(CancellationToken ct)
    {
        if (!CanBuild) return false;
        busy = true; checking = CancellationTokenSource.CreateLinkedTokenSource(ct); ImageReady = false; EnvironmentApplied = false; Error = null;
        string? prepared = null; ControlledScriptPreparation? adapter = null; StateChanged();
        try
        {
            if(IsLegacyScript || IsComponentsMode)await LoadBuildEnvironmentAsync(checking.Token);
            if (!await ResolveBeforeOperation(checking.Token)) { Status = "Сборка отменена"; return false; }
            checking.Token.ThrowIfCancellationRequested();
            var build = WithBuildParameters(Build.Snapshot(context, BuildMethod)); var builder = new RecipeBuilder();
            if(IsLegacyScript)
            {
                if(documents.IsDirty || documents.HasUnresolvedWrites || documents.ImportGuard?.IsBlocked==true || !environment.Current.IsValid || !settings.Document.IsSyntaxValid)
                    throw new InvalidOperationException("Сохраните параметры и исправьте диагностику.");
                return await RunLegacyScriptAsync(await OwnerAsync(),build,checking.Token);
            }
            var targetReference = builder.Reference(build);
            if (SafeReference(targetReference) != targetReference || documents.IsDirty || documents.HasUnresolvedWrites || documents.ImportGuard?.IsBlocked == true || !environment.Current.IsValid || !settings.Document.IsSyntaxValid) throw new InvalidOperationException("Сохраните параметры и исправьте диагностику.");
            if (IsComponentsMode) return await BuildComponentsAsync(build, checking.Token);
            Dictionary<string, string> recipe;
            if (build.Method == "generated")
            {
                var generated = builder.Generate(documents.Project, build);
                foreach (var path in generated.Keys)
                    await documents.AddDocumentAsync(Path.Combine(documents.Project.RepositoryPath, path),
                        path.EndsWith("/Dockerfile", StringComparison.Ordinal) ? Configuration.DocumentRole.Dockerfile : Configuration.DocumentRole.DockerBuildFile, checking.Token);
                recipe = generated.Keys.ToDictionary(path => path[".v8-ci/docker/".Length..], path => documents.Get(Path.Combine(documents.Project.RepositoryPath, path)).Draft);
                if (!RecipeBuilder.MatchesSourceRequirements(recipe["Dockerfile"], build.RequiresEdt))
                {
                    Error = "Формат исходников изменился. Создайте / обновите файлы сборки и сохраните рецепт.";
                    Status = "Рецепт сборки устарел";
                    return false;
                }
                if (generated.Keys.Any(path => documents.Get(Path.Combine(documents.Project.RepositoryPath, path)).OriginalHash is null)) throw new IOException("Сначала создайте и сохраните рецепт.");
            }
            else recipe = build.Method == "script" ? [] : ExistingRecipe(build);
            if (recipe.Values.Any(text => SensitiveValuesCollector.ContainsSecret(documents, environment, text))) throw new InvalidOperationException("Рецепт содержит закрытое значение.");
            var owner = await OwnerAsync(); var source = documents; var sourceEnvironment = environment;
            var sourceDrafts = source.Documents.ToDictionary(file => file.Path, file => file.DraftHash);
            var targetProfile = profile?.Name; var targetVariable = variable;
            Status = "Подготовка контекста"; StateChanged();
            PreparedOnecImagesRecipe? onec = null;
            if (build.Method == "script")
            {
                if (!IsControlledScript) throw new InvalidOperationException("Внешний скрипт требует отдельного подтверждения доверия.");
                onec = await new OnecImagesRecipe().PrepareAsync(source.Project,build,checking.Token);
                prepared = onec.ContextDirectory;
                adapter = await new ScriptAdapter().PrepareControlledLaunchAsync(source.Project,checking.Token);
                var hashes = owner.FileHashes.ToDictionary(pair=>pair.Key,pair=>pair.Value,StringComparer.OrdinalIgnoreCase);
                foreach (var pair in onec.SourceHashes) hashes[pair.Key]=pair.Value;
                owner = new(owner.Id,owner.Project,owner.Kind,owner.Executable,owner.Arguments,owner.WorkingDirectory,owner.Environment,hashes.Keys.ToArray(),owner.SensitiveValues,hashes);
            }
            else prepared = build.Method == "generated" ? await BuildContext.PrepareAsync(source.Project, build, checking.Token) : await BuildContext.PrepareExistingAsync(source.Project, build, recipe, checking.Token);
            preparedContexts.Add(prepared); preparedContextPath = prepared; Changed(nameof(PreparedContextPath));
            foreach (var pair in recipe.Where(pair => build.Method == "generated" && pair.Key != "build.env"))
            {
                var path = Path.Combine(prepared, pair.Key);
                Directory.CreateDirectory(Path.GetDirectoryName(path)!); await File.WriteAllTextAsync(path, pair.Value, new UTF8Encoding(false), checking.Token);
            }
            operation ??= new(owner.Executable, registry, probeEnvironment); operation.Changed -= StateChanged; operation.Changed += StateChanged; operation.Output -= Append; operation.Output += Append;
            ClearOperationLog(); Status = "Сборка образа"; StateChanged();
            DockerOperationResult result;
            try { result = await operation.BuildAsync(owner, build.Context, new(targetReference, prepared, Path.Combine(prepared, "Dockerfile"), build.NoCache, build.PullBase,adapter?.Launch,onec?.BuildArguments), checking.Token); }
            finally { adapter?.Dispose(); }
            if (!result.Succeeded || result.Image is null) { Status = result.Uncertain ? "Статус сборки неизвестен · проверьте Docker" : result.ExitCode is { } code && code != 0 ? "Сборка не выполнена · код выхода " + code : "Сборка отменена"; return false; }
            selectedImage = result.Image; candidateReference = result.Image.Reference; Changed(nameof(CandidateReference)); ImageReady = true; Status = "Образ собран"; Changed(nameof(SelectedImage)); Changed(nameof(Reference));
            // A successful build is the image for the selected CI profile.
            {
                if (!await ConfirmApplyAsync(result.Image.Reference)) { Status = "Образ собран, настройки не применены"; return true; }
                if (!ReferenceEquals(source, documents) || !ReferenceEquals(sourceEnvironment, environment) || source.Documents.Any(file => !sourceDrafts.TryGetValue(file.Path, out var hash) || hash != file.DraftHash) ||
                    !await ReadinessService.FilesMatchAsync(owner, checking.Token))
                { Status = "Образ собран, настройки не применены"; return true; }
                new ImageApplication(environment, targetProfile, settings).PrepareApply(documents, targetVariable, result.Image);
                reference = result.Image.Reference; Changed(nameof(Reference));
                EnvironmentApplied = await SaveAfterSuccess(checking.Token);
                Status = EnvironmentApplied ? "Образ собран, настройки сохранены" : "Образ собран · настройки не сохранены; нажмите «Сохранить»";
            }
            return true;
        }
        catch (OperationCanceledException) { Status = ImageReady ? "Образ собран, настройки не применены" : "Сборка отменена"; return ImageReady; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException or KeyNotFoundException or TimeoutException)
        { Status = ImageReady ? "Образ собран, настройки не применены" : "Сборка не выполнена"; Error = error is ScriptPrerequisiteException ? error.Message : IsComponentsMode ? SafeReference(error.Message) == error.Message ? error.Message : "Сборка не выполнена: сообщение содержит закрытые значения." : "Проверьте сохранённый рецепт, дистрибутивы и Docker context."; return ImageReady; }
        finally { try { adapter?.Dispose(); } finally { checking.Dispose(); checking = null; busy = false; StateChanged(); } }
    }
}

public sealed record DockerBuildMethodChoice(string Id, string Label);
