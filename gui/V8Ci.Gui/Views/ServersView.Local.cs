using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed record ServerTargetChoice(string Name, ServerProfile? Profile);

public partial class ServersView
{
    private LocalDesktopInfo? localDesktop;
    private int localPageRevision;

    internal async Task ShowLocalCardAsync(CancellationToken ct, LocalDesktopInfo? suppliedDesktop = null)
    {
        var revision = ++localPageRevision;
        ServerToolbar.Visibility = Visibility.Visible;
        Shell.ServersPageTitle = "Серверы";
        ContentPanel.Children.Clear();
        if (Shell.Documents is not { } documents) return;
        var key = LocalProjectKey.From(documents);
        try
        {
            var preferences = await Shell.LocalImages.InitializeAsync(key, documents, ct);
            var cli = Shell.Run?.ExecutablePath ?? Path.Combine(AppContext.BaseDirectory, "v8-ci.exe");
            var version = suppliedDesktop is null ? await new StartupCliCheck().CheckAsync(Path.GetDirectoryName(cli)!, ct) : null;
            if (ct.IsCancellationRequested || selected is not null || revision != localPageRevision || Shell.Documents != documents) return;
            ContentPanel.Children.Add(Row("v8-ci", version?.Version ?? Shell.WindowTitle));
            string? dockerError = null;
            try { localDesktop = suppliedDesktop ?? await new LocalDesktop(DockerExecutable(), Shell.Operations).ProbeAsync(LocalOwner(documents), ct); }
            catch (Exception error) when (error is IOException or TimeoutException or System.Text.Json.JsonException)
            { localDesktop = null; dockerError = error.Message; }
            if (ct.IsCancellationRequested || selected is not null || revision != localPageRevision || Shell.Documents != documents) return;
            ContentPanel.Children.Add(Row("Docker", localDesktop is { } desktop ? "Docker работает · Версия " + desktop.Version : dockerError ?? "Docker Desktop недоступен",
                Button("Образы", () => ShowLocalImagesAsync(ct), localDesktop is not null)));
            var profile = Shell.Run?.SelectedProfile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
            var binding = preferences.WorkingImage;
            var hasSession = Shell.LocalImageBuilds.ContainsKey(key);
            var update = Button(hasSession ? "Открыть сборку" : "Обновить CI-образ", () => ShowLocalImageBuildAsync(ct),
                hasSession || localDesktop is not null && preferences.PendingApply is null && Shell.Operations.CanUseProject(documents.Project));
            update.SetResourceReference(StyleProperty, "PrimaryButton");
            var configuredImage=Shell.Run?.RunImageReference;
            var actions=new List<Button>{update};
            if(hasSession)
                actions.Add(Button("Обновить CI-образ",()=>StartNewLocalImageBuildAsync(key,ct),localDesktop is not null));
            if(preferences.PreviousImage is {} previous && localDesktop is {} rollbackDesktop)
                actions.Add(Button("Откатить образ",async()=>
                {
                    await new LocalImageCatalog(DockerExecutable(),Shell.Operations,Shell.LocalImages).SelectAsync(LocalOwner(documents),rollbackDesktop,key,previous.Image,ct);
                    Shell.Run?.ImageSelectionChanged();ShowResult("Предыдущий образ выбран для CI.");await ShowLocalCardAsync(ct);
                },preferences.PendingApply is null&&Shell.Operations.CanUseProject(documents.Project)));
            ContentPanel.Children.Add(Row("Рабочий CI-образ", binding?.Image.Reference ?? (string.IsNullOrWhiteSpace(configuredImage)?"Образ для запуска не выбран":configuredImage), actions.ToArray()));
            ContentPanel.Children.Add(ProjectFilesButton(true, OpenLocalProjectFiles));
            if (preferences.PendingApply is not null)
                ContentPanel.Children.Add(Row("Незавершённое применение образа", "Проверьте состояние прежней операции перед новым запуском.", Button("Проверить результат", async () =>
                {
                    var result = await new LocalImageApplication(Shell.LocalImages, Shell.Operations, DockerExecutable()).ReconcileAsync(key, documents, ct);
                    ShowResult(result.Message, !result.Uncertain); await ShowLocalCardAsync(ct);
                })));
            ContentPanel.Children.Add(Buttons(Button("История", () => { Shell.ReturnToLocal(); Shell.SelectedSection = 7; }),
                Button("Запуск", () => { Shell.ReturnToLocal(); Shell.SelectedSection = 0; })));
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or InvalidOperationException or UnauthorizedAccessException or System.Text.Json.JsonException)
        { if (revision == localPageRevision && selected is null) ShowResult(error.Message, false); }
    }

    internal Task StartNewLocalImageBuildAsync(LocalProjectKey key,CancellationToken ct)
    {
        if(Shell.Documents is not {} documents||LocalProjectKey.From(documents)!=key||
            !Shell.LocalImageBuilds.TryGetValue(key,out var session)||session.Result is not {Uncertain:false}||
            Shell.LocalImages.Read(key)?.PendingApply is not null||!Shell.Operations.CanUseProject(documents.Project))
            throw new IOException("Прежняя сборка ещё не завершена или требует проверки. Откройте сборку и проверьте состояние.");
        Shell.LocalImageBuilds.Remove(key);
        return ShowLocalImageBuildAsync(ct);
    }

    private static Dictionary<string,string> HostEnvironment() => Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .ToDictionary(pair => (string)pair.Key, pair => (string)pair.Value!, StringComparer.OrdinalIgnoreCase);
    private static string DockerExecutable() => DockerRuntime.LocateExecutable(HostEnvironment());
    private OperationSnapshot LocalOwner(DocumentSet documents) => new(Guid.NewGuid(), documents.Project, OperationKind.DockerBuild,
        DockerExecutable(), [], documents.Project.RepositoryPath, HostEnvironment(), documents.Documents.Select(file => file.Path).ToArray(), [],
        documents.Documents.ToDictionary(file => file.Path, file => file.OriginalHash, StringComparer.OrdinalIgnoreCase));

    private async Task ShowLocalImagesAsync(CancellationToken ct)
    {
        ++localPageRevision;
        if(Shell.Documents is not {} documents)return;
        Shell.ServersPageTitle="Образы на текущем ПК";ServerToolbar.Visibility=Visibility.Visible;
        ContentPanel.Children.Clear();
        RenderImageNavigation(()=>ShowLocalCardAsync(ct));
        var loading=Text("Чтение образов Docker на текущем ПК…");
        var meter=new ProgressBar{IsIndeterminate=true,Height=8,Margin=new Thickness(0,8,0,12)};
        ContentPanel.Children.Add(loading);ContentPanel.Children.Add(meter);
        try
        {
        var owner=LocalOwner(documents);
        var desktop=await new LocalDesktop(DockerExecutable(),Shell.Operations).ProbeAsync(owner,ct);
        var catalog=new LocalImageCatalog(DockerExecutable(),Shell.Operations,Shell.LocalImages);
        var images=await catalog.ListAsync(owner,desktop,ct);
        if(selected is not null || Shell.Documents!=documents || ct.IsCancellationRequested)return;
        ContentPanel.Children.Clear();
        RenderImageNavigation(()=>ShowLocalCardAsync(ct),Button("Обновить список",()=>ShowLocalImagesAsync(ct)),Button("Получить из registry",()=>ShowLocalRegistryAsync(owner,desktop,catalog,ct)));
        var key=LocalProjectKey.From(documents);
        var preferences=Shell.LocalImages.Read(key)!;
        var active=preferences.WorkingImage;
        if(active?.EngineId!=desktop.EngineId||active?.Image.Endpoint!=desktop.Identity.Endpoint)active=null;
        var configuredImage=preferences.WorkingImage is null?Shell.Run?.RunImageReference:null;
        var activeReference=images.FirstOrDefault(image=>image.Id==active?.Image.Id&&image.Reference==active.Image.Reference)?.Reference
            ??images.FirstOrDefault(image=>image.Id==active?.Image.Id)?.Reference
            ??images.FirstOrDefault(image=>image.Reference==configuredImage)?.Reference;
        RenderImageSearch("local:"+key.ProjectId,images.OrderByDescending(image=>image.Reference==activeReference).ToArray(),image=>
        {
            var used=image.Reference==activeReference;
            var delete=Button("Удалить",async()=>
            {
                var affected=Shell.LocalImages.RemovalProjects(desktop,new(image.Reference,image.Id,0,desktop.Identity.Context,desktop.Identity.Endpoint,desktop.Identity.Fingerprint));
                var warning=affected.Count==0?"":"\nСвязанные проекты (при удалении образа привязки будут сняты):\n"+string.Join("\n",affected);
                if(!Confirm("Удалить образ "+image.Reference+" с текущего ПК?"+warning,"Удалить образ"))return;
                await catalog.RemoveAsync(owner,desktop,image.Reference,image.Id,ct);
                Shell.Run?.ImageSelectionChanged();
                ShowResult("Образ удалён с текущего ПК.");await ShowLocalImagesAsync(ct);
            },preferences.PendingApply is null&&Shell.Operations.CanUseProject(documents.Project));
            var actions=new List<Button>();
            if(!used)actions.Add(Button("Использовать для CI",async()=>
            {
                await CheckImageCompatibilityAsync(()=>catalog.SelectCheckedAsync(owner,desktop,key,image,ImageCompatibility.RequiresEdt(documents),ct));
                Shell.Run?.ImageSelectionChanged();ShowResult("Образ проверен и выбран для CI.");await ShowLocalImagesAsync(ct);
            },preferences.PendingApply is null&&Shell.Operations.CanUseProject(documents.Project)));
            actions.Add(delete);
            return RenderImageRow(image,used,"Используется для CI",actions.ToArray());
        },image=>image.IsCiImage||image.Reference==activeReference,
            image=>ProjectImages.Matches(image,documents.Project.Name,new[]{activeReference,Shell.Run?.RunImageReference,preferences.PreviousImage?.Image.Reference,preferences.Composition.TargetRepository}));
        if(images.Count==0)ContentPanel.Children.Add(Text("На текущем ПК нет образов."));
        }
        catch(Exception error) when(error is IOException or System.Text.Json.JsonException or InvalidOperationException or TimeoutException)
        {loading.Text="Не удалось получить список образов Docker. Повторите попытку.";throw;}
        finally{ContentPanel.Children.Remove(meter);}
    }

    private async Task ShowLocalRegistryAsync(OperationSnapshot owner,LocalDesktopInfo desktop,LocalImageCatalog catalog,CancellationToken ct)
    {
        ContentPanel.Children.Clear();
        Shell.ServersPageTitle="Получить из registry";
        var key=LocalProjectKey.From(Shell.Documents!);
        var preferences=Shell.LocalImages.Read(key);
        var reference=preferences?.WorkingImage?.Image.Reference??Shell.Run?.RunImageReference;
        var registry=reference is null or "" or "Не задан" or "[скрыто]"
            ?preferences?.Composition.TargetRepository?.Split('/')[0]:ServerImageTarget.Registry(new ServerProfile{WorkingImage=reference});
        var host=registry is null or "local"?"":registry;
        var config=RegistryDockerConfig.ForDesktop(owner);
        var query=new LocalRegistryCatalog(config);
        var form=new RegistryPullView(host,null,ct,async reference=>
        {
            await catalog.PullAsync(owner,desktop,reference,ct);
            ShowResult("Образ загружен на текущий ПК.");await ShowLocalImagesAsync(ct);
        },()=>ShowLocalImagesAsync(ct),query.ListRepositoriesAsync,query.ListTagsAsync,
            (registry,user,password,token)=>catalog.LoginAsync(owner,desktop,registry,user,password,token),
            history:new RegistryLoginHistory(),connectionKey:System.Text.Json.JsonSerializer.Serialize(new[]{desktop.Identity.Endpoint,config}));
        ContentPanel.Children.Add(form);await form.InitializeAsync();
    }
    internal async Task ShowLocalImageBuildAsync(CancellationToken ct)
    {
        if (Shell.Documents is not { } documents || Shell.EnvironmentSettings is null) return;
        ++localPageRevision;
        var key = LocalProjectKey.From(documents);
        if (Shell.LocalImageBuilds.TryGetValue(key, out var running)) { ShowLocalBuildStatus(key, running); return; }
        var preferences = await Shell.LocalImages.InitializeAsync(key, documents, ct);
        Shell.ServersPageTitle = "Обновить CI-образ";
        ServerToolbar.Visibility = Visibility.Collapsed;
        ContentPanel.Children.Clear();
        if(preferences.LastRegistryPublicationBuildId is {} publicationBuild&&preferences.LastRegistryPublicationReference is {} publicationReference)
            ContentPanel.Children.Add(Text((ReadLocalPublication(publicationBuild,publicationReference)??
                new(RegistryPublicationStatus.Unconfirmed)).Message));
        var composition = new ImageCompositionView(this, preferences.Composition, false);
        composition.BasePassword.Password = await Shell.LocalImages.ReadBasePasswordAsync(key) ?? "";
        ContentPanel.Children.Add(composition);
        foreach (var notice in preferences.Notices) ContentPanel.Children.Add(Text(notice));
        var currentImage = preferences.WorkingImage?.Image.Reference ?? Shell.Run?.RunImageReference;
        var registry = currentImage is null or "" or "Не задан" or "[скрыто]" ? "local" :
            ServerImageTarget.Registry(new ServerProfile { WorkingImage = currentImage });
        var savedRepository = preferences.Composition.TargetRepository;
        var repository = registry + "/" + (savedRepository is null ? LocalProjectRepository(documents.Project.Name) :
            savedRepository[(savedRepository.IndexOf('/') + 1)..]);
        ImageRegistryEditor? destination = null;
        destination = new ImageRegistryEditor("Итоговый образ", repository.Split('/')[0], "", value =>
        {
            var slash = repository.IndexOf('/');
            repository = value + (slash >= 0 ? repository[slash..] : "/" + repository);
            ServerImageTarget.ValidateQualifiedRepository(repository);
            RefreshDestination(); return Task.CompletedTask;
        });
        void RefreshDestination()
        {
            var slash = repository.IndexOf('/');
            try
            {
                var reference = LocalImageBuild.Reference(composition.ReadInputs(), repository);
                destination?.SetReference(repository[..slash], reference[slash..]);
            }
            catch (Exception error) when (error is ArgumentException or InvalidOperationException)
            { destination?.SetReference(repository[..slash], repository[slash..] + ": укажите версии"); }
        }
        composition.Changed += (_, _) => RefreshDestination();
        ContentPanel.Children.Add(destination); RefreshDestination();
        try
        {
            var registryOwner=LocalOwner(documents);
            var registryDesktop=await new LocalDesktop(DockerExecutable(),Shell.Operations).ProbeAsync(registryOwner,ct);
            destination.SetKnownRegistries(KnownRegistries(DesktopRegistryKey(registryDesktop,RegistryDockerConfig.ForDesktop(registryOwner))));
        }
        catch(Exception error) when(TransferError(error))
        { StatusText.Text="Список registry недоступен. Проверьте Docker Desktop перед сборкой."; }
        var check = Button("Проверить состав", async () =>
        {
            var inputs = composition.ReadInputs() with { TargetRepository = repository,UpdateRegistry=destination.Publication.IsChecked==true };
            var reference = LocalImageBuild.Reference(inputs, repository);
            _ = ServerImageBuild.GenerateRecipe(inputs, RecipeBuilder.RuntimeRunnerVersion);
            foreach (var input in new[] { inputs.Base, inputs.Platform, inputs.Edt }.OfType<RemoteImageInput>())
            {
                var path = Path.GetFullPath(input.LocalPath, documents.Project.RepositoryPath);
                SeedPreparation.RequireRegular(path);
                if (!File.Exists(path) || new FileInfo(path).Length == 0) throw new IOException("Не найден исходный файл: " + path);
            }
            var desktop = await new LocalDesktop(DockerExecutable(), Shell.Operations).ProbeAsync(LocalOwner(documents), ct);
            inputs=await CheckRegistryPublicationAsync(inputs,null,null,desktop,ct);
            if(repository!=inputs.TargetRepository||destination.Publication.IsChecked!=inputs.UpdateRegistry||Shell.Documents!=documents)
                throw new IOException("Настройки изменились во время проверки registry. Проверьте состав повторно.");
            var oldForm = ContentPanel.Children.Cast<UIElement>().ToArray();
            ContentPanel.Children.Clear();
            ContentPanel.Children.Add(Row("Исходная база", inputs.Base.LocalPath));
            ContentPanel.Children.Add(Row("Платформа 1С · " + inputs.PlatformVersion, inputs.Platform.LocalPath));
            ContentPanel.Children.Add(Row("EDT", inputs.Edt is null ? "Без EDT" : inputs.EdtVersion + " · " + inputs.Edt.LocalPath));
            ContentPanel.Children.Add(Row("v8-runner", inputs.RunnerRepository + " · " + inputs.RunnerRevision));
            ContentPanel.Children.Add(Row("Новый образ", reference));
            var build = new Button { Content = "Собрать на текущем ПК", Margin = new Thickness(0, 0, 8, 4) };
            build.SetResourceReference(StyleProperty, "PrimaryButton");
            build.Click += async (_, _) =>
            {
                build.IsEnabled = false;
                try
                {
                    if (Shell.Documents != documents || selected is not null) throw new IOException("Проект или цель изменились; откройте мастер заново.");
                    if (!Shell.Operations.CanUseProject(documents.Project)) throw new IOException("Проект занят другой операцией.");
                    await RequirePublicationConnectionAsync(inputs,null,null,desktop,ct);
                    if(inputs.UpdateRegistry==true&&RegistryDockerConfig.ForDesktop(LocalOwner(documents))!=inputs.RegistryDockerConfigDirectory)
                        throw new IOException("Каталог авторизации Docker изменился. Проверьте состав повторно.");
                    var latest = Shell.LocalImages.Read(key)!;
                    if (latest.PendingApply is not null) throw new IOException("Предыдущее применение не завершено.");
                    await Shell.LocalImages.SaveAsync(key, latest with { Composition = inputs, Notices = [] }, ct);
                    await Shell.LocalImages.SaveBasePasswordAsync(key, composition.BasePassword.Password.Length == 0 ? null : composition.BasePassword.Password);
                    var password = composition.BasePassword.Password; composition.BasePassword.Clear();
                    var profile = Shell.Run?.SelectedProfile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
                    var host = HostEnvironment();
                    var resolved = await Shell.EnvironmentSettings!.CreateSnapshotAsync(host);
                    if (resolved.TryGetValue("ONEC_HASP_SERVER", out var license)) host["ONEC_HASP_SERVER"] = license;
                    var owner = LocalOwner(documents);
                    owner = new(owner.Id, owner.Project, owner.Kind, owner.Executable, owner.Arguments, owner.WorkingDirectory, host,
                        owner.LockedPaths, SensitiveValuesCollector.Collect(documents, Shell.EnvironmentSettings, resolved), owner.FileHashes);
                    var previous = await new DockerClient(DockerExecutable(), owner).FindTagAsync(desktop.Identity.Context, reference, ct);
                    var target = new LocalBuildTarget(key, profile, desktop, owner, reference, previous?.Id)
                        { OriginalBinding = latest.WorkingImage,ProjectSelection=true };
                    var session = new LocalImageBuildSession(reference);
                    Shell.LocalImageBuilds[key] = session;
                    ShowLocalBuildStatus(key, session);
                    var environment = Shell.EnvironmentSettings;
                    session.Observation = BuildLocalAsync(session, target, inputs, password, documents, environment!);
                    await session.Observation;
                }
                catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or OperationCanceledException or UnauthorizedAccessException or TimeoutException or System.Net.Http.HttpRequestException)
                { ShowResult(error.Message, false); build.IsEnabled = true; }
            };
            ContentPanel.Children.Add(Buttons(build, Button("Назад", () =>
            { ContentPanel.Children.Clear(); foreach (var child in oldForm) ContentPanel.Children.Add(child); })));
        });
        check.SetResourceReference(StyleProperty, "PrimaryButton");
        ContentPanel.Children.Add(Buttons(check, Button("Назад", () => { composition.BasePassword.Clear(); ShowCard(); })));
    }

    private async Task BuildLocalAsync(LocalImageBuildSession session, LocalBuildTarget target, RemoteImageInputs inputs, string password,
        DocumentSet documents, V8Ci.Gui.Security.EnvironmentWorkspace environment)
    {
        try
        {
            var operation = new LocalImageBuild(DockerExecutable(), Shell.Operations);
            operation.Output += line => Dispatcher.BeginInvoke(() => session.Append(line.Text));
            var result = await operation.BuildAndApplyAsync(target, inputs, password,
                new Progress<LocalBuildProgress>(session.Report), async (built, token) =>
                {
                    session.Report(new("apply", ""));
                    var preferences = Shell.LocalImages.Read(target.Project)!;
                    await Shell.LocalImages.SaveAsync(target.Project, preferences with { Composition = built.Composition! }, token);
                    var application = new LocalImageApplication(Shell.LocalImages, Shell.Operations, DockerExecutable());
                    return await application.ApplyAsync(built.Target!, built, documents, environment, token);
                }, session.Cancellation.Token);
            if (result.Application?.Applied == true && Shell.Documents == documents && Shell.Run is { InputsEditable: true } run)
            { run.DockerContext = target.Desktop.Identity.Context;run.ImageSelectionChanged(); }
            if(inputs.UpdateRegistry==true&&result is {Verified:true,Uncertain:false,Application.Applied:true}&&result.Candidate is {} candidate)
            {
                try
                {
                var preferences=Shell.LocalImages.Read(target.Project)!;
                await Shell.LocalImages.SaveAsync(target.Project,preferences with{LastRegistryPublicationBuildId=target.Owner.Id,
                    LastRegistryPublicationReference=target.FinalReference},CancellationToken.None);
                session.Publication=await PublishLocalImageAsync(target.Owner,target.Desktop,inputs,target.FinalReference,
                    candidate.Id,target.Owner.Id,session.Cancellation.Token);
                }
                catch(Exception error) when(TransferError(error))
                {
                    session.Publication=new(RegistryPublicationStatus.Warning,
                        Warning:"Не удалось сохранить или выполнить публикацию. Собранный образ сохранён.");
                }
            }
            session.Finish(result);
        }
        catch (Exception error) when (error is IOException or InvalidOperationException or ArgumentException or OperationCanceledException or UnauthorizedAccessException or TimeoutException or System.Net.Http.HttpRequestException)
        { session.Finish(new(null, target.FinalReference, false, true, error.Message, session.Clock.Elapsed)); }
    }

    private void ShowLocalBuildStatus(LocalProjectKey key, LocalImageBuildSession session)
    {
        imagePoll.Stop();
        ++localPageRevision; Shell.ServersPageTitle = "Обновить CI-образ"; ServerToolbar.Visibility = Visibility.Collapsed;
        ContentPanel.Children.Clear();
        var progress = new RemoteImageBuildProgressView(session.Reference, local: true, transfer: session.ServerTarget is not null);
        var follow = new CheckBox { Content = "Автопрокрутка", IsChecked = true, Margin = new Thickness(0, 8, 0, 8) };
        var log = new TextBox { IsReadOnly = true, AcceptsReturn = true, Height = 300,
            VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto,
            FontFamily = new System.Windows.Media.FontFamily("Consolas"), FontSize = 12 };
        FillBuildLogViewport(log);
        ContentPanel.Children.Add(progress); ContentPanel.Children.Add(follow); ContentPanel.Children.Add(log);
        var actions = new WrapPanel(); ContentPanel.Children.Add(actions);
        var cancel = Button("Отменить", () => session.Cancellation.Cancel());
        var fresh = Button("Новая сборка", () =>
        {
            if (session.ServerTarget is { } server)
            {
                Shell.LocalImageTransfers.Remove((key,server.Id));
                return ShowImageBuild(server,session.ServerTransport!,ConnectionToken);
            }
            Shell.LocalImageBuilds.Remove(key); return ShowLocalImageBuildAsync(ConnectionToken);
        });
        actions.Children.Add(Button("В карточку", async () =>
        { if(session.ServerTarget is null)await ShowLocalCardAsync(ConnectionToken);else ShowCard(); }));
        var retry = Button("Повторить передачу", () => ResumeLocalTransferAsync(selected??session.ServerTarget!, ssh??session.ServerTransport!, key, ConnectionToken));
        retry.Visibility = Visibility.Collapsed;
        actions.Children.Add(retry);
        var review=Button("Проверить прежнюю сборку",()=>ReviewLocalPreparationAsync(selected??session.ServerTarget!,key,ConnectionToken));
        review.Visibility=Visibility.Collapsed;actions.Children.Add(review);
        var change=Button("Изменить состав",()=>ChangeLocalTransferCompositionAsync(selected??session.ServerTarget!,ssh??session.ServerTransport!,key,ConnectionToken));
        change.Visibility=Visibility.Collapsed;actions.Children.Add(change);
        actions.Children.Add(cancel); actions.Children.Add(fresh);
        void Refresh()
        {
            if (!ContentPanel.Children.Contains(progress) || Shell.Documents is not { } documents || LocalProjectKey.From(documents) != key ||
                (session.ServerTarget is null ? selected is not null : selected?.Id != session.ServerTarget.Id)) return;
            progress.LocalProgress(session.Progress);
            if (log.Text != session.Log) UpdateImageBuildLog(log, session.Log, follow.IsChecked == true);
            var result = session.Result;
            cancel.Visibility = result is null ? Visibility.Visible : Visibility.Collapsed;
            fresh.Visibility = result is not null && !result.Uncertain &&
                (session.ServerTarget is null || session.DeliveryError is null) ? Visibility.Visible : Visibility.Collapsed;
            retry.Visibility = result is not null && session.ServerTarget is not null && session.LocalReadyResult is not null &&
                session.DeliveryError is not null ? Visibility.Visible : Visibility.Collapsed;
            review.Visibility=result is not null&&session.ServerTarget is not null&&(result.Uncertain||
                session.DeliveryUncertain&&Shell.Operations.Active.Any(record=>record.Project.Id==key.ProjectId))
                ?Visibility.Visible:Visibility.Collapsed;
            change.Visibility=retry.Visibility;
            progress.Elapsed(result?.Duration ?? session.Clock.Elapsed, result is not null);
            if (result is null) return;
            var success = session.Successful;
            var message=session.DeliveryError??session.DeliveryWarning??(session.ServerTarget is not null&&success?"CI-образ готов на ПК и на сервере":null);
            if(session.Publication is {} publication)
                message=(message is null?"":message+"\n")+publication.Message;
            progress.LocalResult(session.Progress, result, success, message, session.DeliveryUncertain);
            if (!session.Notified)
            { session.Notified = true; ShowResult(message ?? result.Error ?? result.Application?.Message ?? "Сборка завершена.", success, showBanner:false); }
        }
        session.Changed += Refresh;
        progress.Unloaded += (_, _) => session.Changed -= Refresh;
        Refresh();
    }

    private static string LocalProjectRepository(string name)
    {
        var value = System.Text.RegularExpressions.Regex.Replace(name.ToLowerInvariant(), "[^a-z0-9._-]+", "-").Trim('.', '-', '_');
        return value.Length == 0 ? "project-ci" : value + "-ci";
    }
}
