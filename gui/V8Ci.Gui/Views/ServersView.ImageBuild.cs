using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Threading;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private Guid? displayedImageOperation;
    private RemoteImageBuildProgressView? displayedImageProgress;
    private TextBox? displayedImageLog;
    private readonly CheckBox imageLogAutoScroll = new() { Content = "Автопрокрутка", IsChecked = true, Margin = new(0,8,0,8) };
    private readonly DispatcherTimer imagePoll = new() { Interval = TimeSpan.FromSeconds(4) };
    private readonly Dictionary<Guid,RemoteImageInputs> imageDrafts = [];
    private bool imageTimerRegistered;

    private async Task StartNewServerBuildAsync(ServerProfile profile,IServerSsh transport,CancellationToken ct)
    {
        await using(var lease=await AcquireServerInputLeaseAsync(profile,ct))
        {
            profile=CurrentProfile(profile);
            if(profile.LocalImageDelivery is not null||profile.PendingMaintenance is not null||profile.PendingImageChange is not null)
                throw new IOException("Сначала завершите текущую операцию с образом.");
            if(profile.ImageOperationId is {} operation)
                profile=await ResetServerBuildAsync(profile,transport,operation,ct);
        }
        await ShowImageBuild(profile,transport,ct);
    }

    internal static FileStream AcquireServerBuildPreparation(Guid operation)
    {
        var directory=Storage.UserStorage.PathFor("service/server-image-preparations");
        Directory.CreateDirectory(directory);
        try
        {
            return new FileStream(Path.Combine(directory,operation.ToString("N")+".lock"),
                FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);
        }
        catch(IOException error) when((error.HResult&0xffff) is 32 or 33)
        {
            throw new IOException("Подготовка прежней сборки ещё выполняется. Дождитесь её завершения.",error);
        }
    }

    private Task<ServerProfile> ResetServerBuildAsync(ServerProfile profile,IServerSsh transport,Guid operation,CancellationToken ct)
        => ResetServerBuildAsync(profile,transport,operation,ct,()=>ClearServerBuild(profile,operation));

    internal static async Task<ServerProfile> ResetServerBuildAsync(ServerProfile profile,IServerSsh transport,Guid operation,
        CancellationToken ct,Func<ServerProfile> clear)
    {
        using var preparation=AcquireServerBuildPreparation(operation);
        var builder=new ServerImageBuild(transport,profile);
        var state=await builder.GetStatusAsync(operation,ct,confirmAbsence:true);
        if(state is not null)
        {
            if(!(state.Verified||state.Status is "failed" or "succeeded" or "ready"))
                throw new IOException("Прежняя сборка ещё не завершена. Откройте сборку и проверьте состояние.");
            if(profile.PendingImageInputs is not null&&state.Status!="failed")
                throw new IOException("Прежний образ ещё требует применения. Откройте сборку и завершите обновление образа.");
            await builder.RequireFinalizationIdleAsync(operation,ct);
        }
        ct.ThrowIfCancellationRequested();
        return clear();
    }

    private ServerProfile ClearServerBuild(ServerProfile profile,Guid operation)
    {
        var key=LocalProjectKey.From(Shell.Documents??throw new IOException("Откройте проект перед сборкой."));
        return store.UpdateConnected(profile,key,current=>
        {
            if(current.ImageOperationId!=operation || current.LocalImageDelivery is not null ||
                current.PendingMaintenance is not null || current.PendingImageChange is not null)
                throw new IOException("Состояние операции изменилось. Обновите карточку сервера.");
            return current with {ImageOperationId=null,PendingImageInputs=null};
        });
    }

    private async Task ShowImageBuild(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        // Card buttons may capture a profile before a completed build saved its inputs.
        var latest = LoadProfiles().FirstOrDefault(item => item.Id == profile.Id);
        if(latest is not null)
        {
            if(latest.ProjectScope!=profile.ProjectScope || !latest.Host.Equals(profile.Host,StringComparison.OrdinalIgnoreCase) || latest.Port!=profile.Port ||
                latest.Username!=profile.Username || latest.HostKeyFingerprint!=profile.HostKeyFingerprint)
                throw new IOException("Подключение сервера изменилось. Подключитесь повторно перед сборкой.");
            profile=latest;
            var index=profiles.FindIndex(item=>item.Id==profile.Id);
            if(index>=0)profiles[index]=profile;
            if(selected?.Id==profile.Id)selected=profile;
        }
        Shell.ServersPageTitle = "Обновить CI-образ";
        ServerToolbar.Visibility = Visibility.Collapsed;
        if (profile.LocalImageDelivery is not null)
        {
            await ResumeLocalTransferAsync(profile,transport,LocalProjectKey.From(Shell.Documents!),ct,observeOnly:true);
            return;
        }
        if (profile.ImageOperationId is { } active)
        {
            await ShowBuildStatusAsync(profile, transport, active, ct);
            return;
        }
        ContentPanel.Children.Clear();
        if(profile.ImageRepository is null)
        {
            var folder=Shell.Documents is { } documents?Path.GetFileName(documents.Project.RepositoryPath.TrimEnd('\\','/')):null;
            profile=profile with {ImageRepository=ServerImageTarget.Repository(profile,folder)};
        }
        var buildLocation=Text(profile.Name + " · Сборка на сервере");
        ContentPanel.Children.Add(buildLocation);
        var steps = Text("Состав образа → Проверка");
        steps.FontWeight = FontWeights.SemiBold;
        steps.Margin = new Thickness(0, 10, 0, 6);
        ContentPanel.Children.Add(steps);
        var loading = new StackPanel
        {
            MaxWidth = 480,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(0, 8, 0, 12)
        };
        const string loadingMessage = "Подготавливаем настройки CI-образа…";
        var loadingText = Text(loadingMessage + "   00:00");
        var meter = new ProgressBar { Height = 6, IsIndeterminate = true, Margin = new Thickness(0, 8, 0, 0) };
        AutomationProperties.SetName(meter, loadingMessage);
        loading.Children.Add(loadingText);
        loading.Children.Add(meter);
        loading.MinWidth = 360;
        ContentPanel.Children.Add(loading);

        var elapsed = System.Diagnostics.Stopwatch.StartNew();
        var timer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        timer.Tick += (_, _) =>
            loadingText.Text = $"{loadingMessage}   {(long)elapsed.Elapsed.TotalMinutes:00}:{elapsed.Elapsed.Seconds:00}";
        timer.Start();

        string? baseProjectName;
        IReadOnlyList<string> serverRegistryChoices = [];
        try
        {
            if (store.Load().Any(item => item.Id == profile.Id))
            {
                await using var inputLease = await AcquireServerInputLeaseAsync(profile, ct);
                try
                {
                    if (!profile.DoNotStoreDistributions) await ServerSoftwareMigration.RunAsync(transport, store, profile, ct);
                    else await ServerRunnerStorage.NormalizeAsync(transport, store, profile, ct);
                }
                catch (Exception error) when (error is IOException or TimeoutException or ArgumentException or Renci.SshNet.Common.SshException)
                { StatusText.Text = "Не удалось проверить сохранённые дистрибутивы. Выберите доступные исходные файлы. " + error.Message; }
                profile = CurrentProfile(profile);
            }
            baseProjectName = ServerImageBuild.RepositoryName(await GitRemoteAsync(Shell.Documents?.Project.RepositoryPath, ct))
                ?? ServerImageBuild.RepositoryName(profile.ProjectUrl) ?? Shell.Documents?.Project.Name;
            try
            {
                var registryConfig = await RegistryDockerConfig.ForServerAsync(transport, profile, ct);
                serverRegistryChoices = KnownRegistries(RegistryDockerConfig.ServerKey(profile, registryConfig));
            }
            catch (Exception error) when (TransferError(error))
            { StatusText.Text = "Список сохранённых registry недоступен. Адрес можно ввести вручную."; }
            if (ct.IsCancellationRequested || !ContentPanel.Children.Contains(loading)) return;
        }
        finally
        {
            timer.Stop();
            ContentPanel.Children.Remove(loading);
        }
        var composition = new ImageCompositionView(this, profile.ImageInputs, true, imageDrafts.GetValueOrDefault(profile.Id));
        ContentPanel.Children.Add(composition);
        var basePassword = composition.BasePassword;
        var id = Guid.NewGuid();
        var service = new ServerImageBuild(transport, profile);
        ImageRegistryEditor? destination = null;
        Button? check = null;
        CheckBox? buildHere = null;
        var validation = Text("");
        validation.SetResourceReference(TextBlock.ForegroundProperty,"ErrorBrush");
        AutomationProperties.SetName(validation,"Ошибка состава CI-образа");
        RemoteImageInputs ReadInputs() => composition.ReadInputs() with
        {
            TargetRepository = ServerImageTarget.QualifiedRepository(profile),
            UpdateRegistry=destination?.Publication.IsChecked==true,
            ProjectName = Shell.Documents?.Project.Name,
            BaseProjectName = baseProjectName,
            ServerWithoutInternet = profile.ServerWithoutInternet, ImageFilesDirectory = profile.ImageFilesDirectory
        };
        void Refresh()
        {
            try
            {
                var layout = service.Describe(id, ReadInputs());
                var slash = layout.Reference.IndexOf('/');
                destination?.SetReference(layout.Reference[..slash], layout.Reference[slash..],
                    IsGitLabWorkingTag(profile,layout.Reference));
                composition.SetServerPaths(layout,buildHere?.IsChecked!=true);
                buildLocation.Text=profile.Name+(buildHere?.IsChecked==true?" · Сборка на ПК и передача на сервер":" · Сборка на сервере");
                validation.Text="";
                if(check is not null)check.IsEnabled=true;
            }
            catch (ArgumentException error)
            {
                destination?.SetReference(ServerImageTarget.Registry(profile), "/" + ServerImageTarget.Repository(profile));
                validation.Text=error.Message;
                if(check is not null)check.IsEnabled=false;
            }
        }
        destination = new ImageRegistryEditor("Итоговый образ", ServerImageTarget.Registry(profile), "", value =>
        {
            RequireRegistryEditable(profile);
            SaveProfile(profile = CurrentProfile(profile) with { Registry = value, ImageRepository = profile.ImageRepository });
            service = new ServerImageBuild(transport, profile); Refresh(); return Task.CompletedTask;
        });
        ContentPanel.Children.Add(destination);
        destination.SetKnownRegistries(serverRegistryChoices);
        buildHere = new CheckBox { Content = "Собирать образ на текущем ПК", IsChecked = false, Margin = new Thickness(0, 8, 0, 8) };
        async Task ChangeBuildLocationAsync()
        {
            if(buildHere.IsChecked==true)
            {
                destination.SetKnownRegistries([]);
                try
                {
                    var owner=LocalOwner(Shell.Documents!);
                    var desktop=await new V8Ci.Gui.Docker.LocalDesktop(DockerExecutable(),Shell.Operations).ProbeAsync(owner,ct);
                    if(buildHere.IsChecked==true)
                        destination.SetKnownRegistries(KnownRegistries(DesktopRegistryKey(desktop,RegistryDockerConfig.ForDesktop(owner))));
                }
                catch(Exception error) when(TransferError(error))
                { StatusText.Text="Не удалось прочитать список registry на ПК. Проверьте Docker Desktop перед сборкой."; }
            }
            else destination.SetKnownRegistries(serverRegistryChoices);
            Refresh();
        }
        buildHere.Checked+=async(_,_)=>await ChangeBuildLocationAsync();
        buildHere.Unchecked+=async(_,_)=>await ChangeBuildLocationAsync();
        ContentPanel.Children.Add(buildHere);
        ContentPanel.Children.Add(validation);
        composition.Changed += (_, _) => Refresh();
        check = Button("Проверить состав", async () =>
        {
            var inputs = ReadInputs();
            imageDrafts[profile.Id] = inputs;
            var form = ContentPanel.Children.Cast<UIElement>().ToArray();
            if (buildHere.IsChecked == true)
            { await ShowLocalTransferPreviewAsync(profile,transport,inputs,basePassword,form,ct,
                ()=>buildHere.IsChecked==true&&ReadInputs()==inputs); return; }
            inputs=await CheckRegistryPublicationAsync(inputs,profile,transport,null,ct);
            var preview = service.Preview(id, inputs);
            if(buildHere.IsChecked==true||ReadInputs()!=inputs with{PublishWorkingTag=false,RegistryDockerConfigDirectory=null,RegistryDockerEndpoint=null,RegistryDockerEngineId=null})
                throw new IOException("Настройки изменились во время проверки registry. Проверьте состав повторно.");
            ContentPanel.Children.Clear();
            ContentPanel.Children.Add(Text(profile.Name + " · Проверка состава"));
            AddImageSummary("Исходная база", inputs.Base.LocalPath, preview.BasePath);
            AddImageSummary("Платформа 1С", inputs.Platform.LocalPath, preview.PlatformPath);
            if (inputs.Edt is null) ContentPanel.Children.Add(Row("EDT", "Без EDT"));
            else AddImageSummary("EDT", inputs.Edt.LocalPath, preview.EdtPath!);
            ContentPanel.Children.Add(Row("v8-runner", RunnerInputSummary(inputs)));
            ServerPath(ContentPanel).Text = preview.RunnerPath;
            ContentPanel.Children.Add(Row("Новый образ", preview.Reference));
            var transferred = new[] { inputs.Base, inputs.Platform, inputs.Edt }.OfType<RemoteImageInput>()
                .Where(file => file.ExistingServerPath is null).Select(file => file.LocalPath)
                .Concat(inputs is { RunnerServerPath: null, RunnerFilePath: {} runnerFile } ? [runnerFile] : [])
                .Where(File.Exists).Sum(file => new FileInfo(file).Length);
            var size = transferred >= 1_000_000_000 ? $"{transferred / 1_000_000_000d:N2} ГБ" : $"{transferred / 1_000_000d:N2} МБ";
            ContentPanel.Children.Add(Text($"Выбраны локальные файлы: {size}. Неизменившиеся файлы повторно не передаются."));
            if (preview.ActivationUnavailableReason is { } reason) ContentPanel.Children.Add(Text(reason));
            var build = Button("Собрать на сервере", async () =>
            {
                await RequirePublicationConnectionAsync(inputs,profile,transport,null,ct);
                if (!Confirm($"Скопировать выбранные файлы и собрать {preview.Reference} на {profile.Name}?", "Собрать CI-образ")) return;
                await using var inputLease=await AcquireServerInputLeaseAsync(profile,ct);
                var missing = await service.VerifyInputsAsync(inputs, ct);
                if (missing.Length > 0) throw new IOException("Сохранённые файлы недоступны: " + string.Join(", ", missing) + ". Выберите соответствующие компоненты заново; для v8-runner выберите репозиторий или версию.");
                // BuildAsync selects reuse versus rebuild before checking the corresponding storage budget.
                var projectKey=LocalProjectKey.From(Shell.Documents??throw new IOException("Откройте проект перед сборкой."));
                using var preparation=AcquireServerBuildPreparation(id);
                profile=store.UpdateConnected(profile,projectKey,current=>
                {
                    if(current.LocalImageDelivery is not null||current.ImageOperationId is not null||current.PendingMaintenance is not null||current.PendingImageChange is not null)
                        throw new IOException("Сначала завершите текущую операцию с образом.");
                    ServerProjectProfiles.RequireUnsharedBuildTarget(current,preview.Reference);
                    return current with{ImageOperationId=id,PendingImageInputs=inputs,ImageRepository=profile.ImageRepository};
                });
                await inputLease.DisposeAsync();
                selected=profile;
                var password = basePassword.Password;
                basePassword.Clear();
                var progressView=new RemoteImageBuildProgressView(preview.Reference,inputs.ServerWithoutInternet,preview.RequiresPush);
                ContentPanel.Children.Clear();
                ContentPanel.Children.Add(progressView);
                if(inputs.ServerWithoutInternet)ContentPanel.Children.Add(Row(OfflineServerSettings.DirectoryLabel,inputs.ImageFilesDirectory));
                StatusText.Text = "";
                try { await service.BuildAsync(id, inputs, password, ct,
                    new Progress<string>(value =>
                    {
                        if(ct.IsCancellationRequested || !ContentPanel.Children.Contains(progressView)) return;
                        progressView.Message(value);
                    }),new Progress<RemoteImageTransferProgress>(value=>
                    {
                        if(!ct.IsCancellationRequested && ContentPanel.Children.Contains(progressView)) progressView.Transfer(value);
                    }),new Progress<OfflinePreparationProgress>(value=>
                    {
                        if(!ct.IsCancellationRequested && ContentPanel.Children.Contains(progressView))progressView.Preparation(value);
                    }),removed=>{store.ClearRemovedDistributionPaths(profile,removed);} ); }
                catch (Exception)
                {
                    if (!ct.IsCancellationRequested)
                    {
                        // A disk/probe failure before remote staging must not leave a phantom active operation.
                        if(await service.GetStatusAsync(id,ct,confirmAbsence:true) is null)
                        {
                            var current=CurrentProfile(profile);
                            if(current.ImageOperationId==id)
                            {
                                profile=ClearServerBuild(current,id);
                                imageDrafts[profile.Id]=inputs;
                                await ShowImageBuild(profile,transport,ct);
                            }
                        }
                        else await ShowBuildStatusAsync(profile, transport, id, ct);
                    }
                    throw;
                }
                preparation.Dispose();
                await ShowBuildStatusAsync(profile, transport, id, ct);
            });
            build.SetResourceReference(StyleProperty, "PrimaryButton");
            ContentPanel.Children.Add(Buttons(build, Button("Назад", () =>
            {
                ContentPanel.Children.Clear();
                foreach (var item in form) ContentPanel.Children.Add(item);
            })));
        });
        check.SetResourceReference(StyleProperty, "PrimaryButton");
        ContentPanel.Children.Add(Buttons(check, Button("Отмена", () => { basePassword.Clear(); ShowCard(); })));
        Refresh();
        await Task.CompletedTask;
    }

    private static string RunnerInputSummary(RemoteImageInputs inputs) =>
        inputs.RunnerFilePath is {} file
            ? $"{file} · {inputs.RunnerVersion}"
            : $"{DisplayRepository(inputs.RunnerRepository)} · {inputs.RunnerRevision}";

    private static string DisplayRepository(string value) =>
        value.TrimEnd('/').EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? value.TrimEnd('/')[..^4] : value;

    internal Panel ImageSection(string title, string? hint = null, Panel? destination = null)
    {
        var body = new StackPanel();
        var heading = new StackPanel { Margin = new Thickness(0, 3, 24, 0) };
        var label = Text(title);
        label.FontWeight = FontWeights.Bold;
        label.FontSize = 15;
        heading.Children.Add(label);
        if (hint is not null)
        {
            var note = Text(hint);
            note.FontSize = 12;
            note.Margin = new Thickness(0, 6, 0, 0);
            note.SetResourceReference(ForegroundProperty, "MutedBrush");
            heading.Children.Add(note);
        }
        var layout = new Grid();
        layout.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(220) });
        layout.ColumnDefinitions.Add(new ColumnDefinition());
        layout.Children.Add(heading);
        Grid.SetColumn(body, 1);
        layout.Children.Add(body);
        var border = new Border { Child = layout, Padding = new Thickness(0, 9, 0, 10), BorderThickness = new Thickness(0, 0, 0, 1) };
        border.SetResourceReference(Border.BorderBrushProperty, "BorderBrush");
        (destination ?? ContentPanel).Children.Add(border);
        return body;
    }

    internal TextBlock ServerPath(Panel panel) => PathSummary(panel,"На сервере");

    internal TextBlock PathSummary(Panel panel, string location)
    {
        var row = new DockPanel { Margin = new Thickness(0, 6, 0, 6) };
        var path = Text("");
        path.TextWrapping = TextWrapping.NoWrap;
        path.TextTrimming = TextTrimming.CharacterEllipsis;
        path.SetBinding(ToolTipProperty, new System.Windows.Data.Binding(nameof(TextBlock.Text)) { Source = path });
        path.FontFamily = new System.Windows.Media.FontFamily("Consolas");
        var copy = CopyPathButton(() => path.Text,location);
        AutomationProperties.SetName(copy, location == "На сервере" ? "Копировать путь на сервере" : "Копировать путь на ПК");
        DockPanel.SetDock(copy, Dock.Right);
        row.Children.Add(copy);
        var label = Text(location);
        label.Width = 95;
        label.SetResourceReference(ForegroundProperty, "MutedBrush");
        DockPanel.SetDock(label, Dock.Left);
        row.Children.Add(label);
        row.Children.Add(path);
        panel.Children.Add(row);
        return path;
    }

    private void AddImageSummary(string title, string local, string remote)
    {
        var body = ImageSection(title);
        PathSummary(body,"На ПК").Text = local;
        ServerPath(body).Text = remote;
    }

    internal static ComboBox SourceOptions(Panel panel, string label, IReadOnlyList<string> values, bool hasCurrent, int selection)
    {
        var box = new ComboBox { Margin = new Thickness(0, 2, 0, 8) };
        AutomationProperties.SetName(box, label);
        for (var i = 0; i < values.Count; i++)
            box.Items.Add(new ComboBoxItem { Content = values[i], IsEnabled = i != 0 || hasCurrent });
        box.SelectedIndex = selection;
        panel.Children.Add(box);
        return box;
    }
    private async Task ShowBuildStatusAsync(ServerProfile profile,IServerSsh transport,Guid operation,CancellationToken ct)
    {
        imagePoll.Stop();
        RemoteImageBuildState? result;
        try{result=await new ServerImageBuild(transport,profile).GetStatusAsync(operation,ct);}
        catch(Exception error) when(error is IOException or TimeoutException or Renci.SshNet.Common.SshException)
        {
            StatusText.Text="Не удалось обновить состояние. Показан последний подтверждённый этап. "+error.Message;
            imagePoll.Start();
            return;
        }
        ct.ThrowIfCancellationRequested();
        if (result is null)
        {
            ContentPanel.Children.Clear();
            ContentPanel.Children.Add(Row("Состояние сборки","Запись операции не найдена. Проверьте соединение перед повтором."));
            ContentPanel.Children.Add(Buttons(Button("Обновить",() => ShowBuildStatusAsync(profile,transport,operation,ct)),
                Button("Вернуться к составу",() => StartNewServerBuildAsync(profile,transport,ct))));
            return;
        }
        if(result.Verified && (profile.PendingImageInputs ?? profile.ImageInputs) is { } composition)
        {
            composition=ServerImageBuild.OperationInputs(result,composition);
            var finalizer=new ServerImageBuild(transport,profile);
            var target=finalizer.Preview(operation,composition).Reference;
            if(result.Reference!=target)
            {
                var publishing=new RemoteImageBuildProgressView(target,composition.ServerWithoutInternet,finalizer.Preview(operation,composition).RequiresPush);
                var requiresPush=finalizer.Preview(operation,composition).RequiresPush;
                publishing.Update(requiresPush?"publish":"verify",requiresPush?"Публикация итогового тега образа":"Сохранение имени образа на сервере");
                ContentPanel.Children.Clear();
                ContentPanel.Children.Add(publishing);
            }
            ServerProfile Update(Func<ServerProfile,ServerProfile> change)
            {
                profile=store.UpdateConnected(CurrentProfile(profile),LocalProjectKey.From(Shell.Documents!),change);
                selected=profile;
                Shell.RefreshConnectedProfile(profile);
                return profile;
            }
            (profile,result)=await FinalizeImageCandidateAsync(profile,transport,composition,result,Update,ct);
            if(finalizer.Preview(operation,composition).PublishAfterBuild&&result.Verified&&result.Reference==target)
            {
                var publication=await finalizer.ReadPublicationAsync(operation,ct);
                if(publication is null && profile.ImageOperationId==operation &&
                    profile.PendingImageInputs?.UpdateRegistry==true && profile.PendingMaintenance is null)
                    publication=await WithProtectedRegistryPushAsync(profile,transport,target,
                        token=>
                        {
                            var currentProfile=CurrentProfile(profile);
                            if(currentProfile.PendingMaintenance is {} pending)
                                SaveProfile(currentProfile with{PendingMaintenance=pending with{RemotePublicationOperationId=operation}});
                            return finalizer.PublishFinalizedAsync(result,composition,token);
                        },ct);
                profile=CurrentProfile(profile);
                result=result with{Publication=publication??new(RegistryPublicationStatus.Unconfirmed)};
            }
            ContentPanel.Children.Clear();
        }
        if(result.RemovedDistributions.Count>0)
        {
            store.ClearRemovedDistributionPaths(profile,result.RemovedDistributions);
            profile=CurrentProfile(profile);
        }
        var snapshot=profile.PendingImageInputs??profile.ImageInputs;
        var displayPlan=snapshot is null?null:new ServerImageBuild(transport,profile).Describe(operation,ServerImageBuild.OperationInputs(result,snapshot));
        var reuse=result.Status is "running" or "staging"&&displayedImageOperation==operation&&displayedImageProgress is not null&&ContentPanel.Children.Contains(displayedImageProgress);
        var progressView=reuse?displayedImageProgress!:new RemoteImageBuildProgressView(displayPlan?.Reference??result.Reference,snapshot?.ServerWithoutInternet??false,
            displayPlan?.RequiresPush??false);
        if(result.Verified || result.Status=="failed")ShowResult(result.Verified?result.Stage=="reused"?"CI-образ не изменился. Отдельные образы подготовлены.":"CI-образ собран и проверен.":"Сборка образа завершилась ошибкой.",result.Verified);
        else StatusText.Text="";
        if(result.Publication is {} publicationResult)
            StatusText.Text=publicationResult.Message;
        progressView.Update(result.Stage,result.Status=="staging"?"Передача файлов не завершена. Состояние можно восстановить после подключения.":
            result.Status=="failed"?"Подробности ошибки в журнале ниже.":result.Stage=="sonar-scanner"?"Sonar Scanner: проверка и подготовка отдельного образа":result.Stage=="save-inputs"?"Сохранение файлов на сервере":"",
            result.Status,result.Verified);
        progressView.Elapsed(result.Duration,result.Status is "succeeded" or "failed");
        if(reuse)
        {
            if(displayedImageLog is null&&!string.IsNullOrWhiteSpace(result.Log))
            {
                displayedImageLog=new TextBox{IsReadOnly=true,Height=230,TextWrapping=TextWrapping.NoWrap,
                    VerticalScrollBarVisibility=ScrollBarVisibility.Auto,HorizontalScrollBarVisibility=ScrollBarVisibility.Auto};
                FillBuildLogViewport(displayedImageLog);ContentPanel.Children.Insert(2,displayedImageLog);
            }
            if(displayedImageLog is {} existing && existing.Text!=result.Log)
            {
                UpdateImageBuildLog(existing,result.Log,imageLogAutoScroll.IsChecked==true);
            }
            imagePoll.Start();return;
        }
        ContentPanel.Children.Clear();
        imageLogAutoScroll.Checked -= ScrollImageLog;
        imageLogAutoScroll.Checked += ScrollImageLog;
        displayedImageOperation=operation;displayedImageProgress=progressView;displayedImageLog=null;
        ContentPanel.Children.Add(progressView);
        ContentPanel.Children.Add(imageLogAutoScroll);
        if (!string.IsNullOrWhiteSpace(result.Log))
        {
            var log = new TextBox { Text = result.Log,IsReadOnly = true,Height = 230,TextWrapping = TextWrapping.NoWrap,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            FillBuildLogViewport(log);
            displayedImageLog=log;
            ContentPanel.Children.Add(log);
            UpdateImageBuildLog(log,result.Log,imageLogAutoScroll.IsChecked==true);
        }
        if (result.Verified)
        {
            profile=CurrentProfile(profile);
            if(profile.LastBuiltImage!=result.Reference||profile.LastBuiltImageId!=result.ImageId)
                SaveProfile(profile=CurrentProfile(profile) with {LastBuiltImage=result.Reference,LastBuiltImageId=result.ImageId});
            if (profile.PendingImageInputs is { } pending)
            {
                pending=ServerImageBuild.OperationInputs(result,pending) with
                {RunnerCommit=result.RunnerCommit,RunnerVersion=result.RunnerVersion,RunnerSha256=result.RunnerSha256};
                var inputBuilder=new ServerImageBuild(transport,profile);
                var confirmed=result.Stage=="reused"||result.InputHashes?.BasePath is not null||pending.BaseProjectName is not null||
                    await inputBuilder.CanRestoreLegacyPublishedBaseAsync(operation,pending,ct);
                if(confirmed)
                {
                    var previous = inputBuilder.Preview(operation,pending);
                    // Reuse does not promote files: keep their previously verified server locations,
                    // including older runner storage paths when the same runner was reselected locally.
                    var savedInputs = result.Stage=="reused"&&profile.ImageInputs is {} original
                        ? ServerImageBuild.RememberLocalPaths(original,pending) : previous.Promote(pending);
                    savedInputs=savedInputs with{UpdateRegistry=pending.UpdateRegistry,PublishWorkingTag=pending.PublishWorkingTag,
                        RegistryDockerConfigDirectory=pending.RegistryDockerConfigDirectory,
                        RegistryDockerEndpoint=pending.RegistryDockerEndpoint,RegistryDockerEngineId=pending.RegistryDockerEngineId};
                    SaveProfile(profile=profile with {ImageInputs=savedInputs,
                        DistributionCleanupInputs=profile.ImageInputs is {} old&&old!=savedInputs
                            ?[..profile.DistributionCleanupInputs,old]:profile.DistributionCleanupInputs});
                    await using var inputLease=await AcquireServerInputLeaseAsync(profile,ct);
                    await using var tagLease=await AcquireServerTagLeaseAsync(profile,result.Reference,ct);
                    profile=CurrentProfile(profile);
                    SaveProfile(profile = profile with { ImageInputs = savedInputs, PendingImageInputs = null });
                    if(!profile.DoNotStoreDistributions)await ServerSoftwareMigration.RunAsync(transport,store,profile,ct);
                    profile=CurrentProfile(profile);
                    await ServerDistributionCleanup.RunAsync(transport,store,profile,result.Reference,result.ImageId!,ct);
                    profile=CurrentProfile(profile);
                    imageDrafts.Remove(profile.Id);
                }
                else StatusText.Text="Образ собран, но путь базы прежней операции не подтверждён. Сохранённые пути оставлены без изменений. Можно начать новую сборку.";
            }
            await RefreshImageCount(profile,transport,ct);
            var activationInputs=profile.ImageInputs is { } stored?ServerImageBuild.OperationInputs(result,stored):null;
            var canActivate=activationInputs is not null && new ServerImageBuild(transport,profile).Preview(operation,activationInputs).IsActivationEligible;
            if (profile.CiProvider == "GitLab" && profile.WorkingImage is not null && result.IsActivationEligible && canActivate && profile.PendingImageChange is null && result.Reference!=profile.WorkingImage)
            {
                ContentPanel.Children.Add(Row("Сейчас в GitLab",profile.WorkingImage));
                ContentPanel.Children.Add(Row("Новый образ",result.Reference,Button("Использовать в GitLab",
                    () => ActivateImageAsync(profile,transport,result.Reference,result.ImageId,result.PublishedDigest,ct))));
            }
        }
        var finished = result.Verified || result.Status is "failed" or "succeeded" or "ready";
        var actions = Buttons(Button("Обновить состояние",() => ShowBuildStatusAsync(profile,transport,operation,ct)),Button("В карточку сервера",ShowCard));
        if (finished)
        {
            actions.Children.Add(Button("Новая сборка",async () => { SaveProfile(profile = profile with { ImageOperationId = null,PendingImageInputs = null }); await ShowImageBuild(profile,transport,ct); }));
            actions.Children.Add(Button("Закрыть результат",() => { SaveProfile(profile with { ImageOperationId = null,PendingImageInputs = null }); ShowCard(); }));
        }
        else if (result.Status == "staging")
            actions.Children.Add(Button("Начать заново",async () =>
            {
                if (!Confirm("Подтвердите, что передача файлов остановлена. Будет создана отдельная операция сборки.", "Начать заново")) return;
                var build = new ServerImageBuild(transport,profile);
                var latest = await build.GetStatusAsync(operation,ct);
                if (latest?.Status != "staging") { await ShowBuildStatusAsync(profile,transport,operation,ct); return; }
                await build.DiscardStagingAsync(operation,ct);
                SaveProfile(profile = profile with { ImageOperationId = null,PendingImageInputs = null });
                await ShowImageBuild(profile,transport,ct);
            }));
        ContentPanel.Children.Add(actions);
        if (!finished)
        {
            if (!imageTimerRegistered)
            {
                imageTimerRegistered = true;
                imagePoll.Tick += async (_,_) =>
                {
                    if (!IsVisible || selected is not { ImageOperationId: { } current } active || ssh is null) { imagePoll.Stop(); return; }
                    await ExecuteAsync(() => ShowBuildStatusAsync(active,ssh,current,ConnectionToken),background:true);
                };
            }
            imagePoll.Start();
        }
    }

    private void ScrollImageLog(object sender,RoutedEventArgs e)
    {
        if(displayedImageLog is {} log) UpdateImageBuildLog(log,log.Text,true);
    }

    internal static void UpdateImageBuildLog(TextBox log,string text,bool autoScroll)
    {
        var vertical=log.VerticalOffset;var horizontal=log.HorizontalOffset;
        if(log.Text!=text) log.Text=text;
        log.Dispatcher.BeginInvoke(() =>
        {
            log.ScrollToVerticalOffset(autoScroll?double.MaxValue:vertical);
            log.ScrollToHorizontalOffset(horizontal);
        },DispatcherPriority.Loaded);
    }

    private async Task ActivateImageAsync(ServerProfile profile,IServerSsh transport,string reference,string? expectedId,string? expectedDigest,CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(expectedId) || string.IsNullOrWhiteSpace(expectedDigest) || profile.WorkingImage is null)
            throw new InvalidOperationException("Невозможно подтвердить образ и текущий тег.");
        var (project,token) = await OpenProviderAsync(provider,profile,ct);
        var previous = await provider.ReadImageVariableAsync(project,token,"*",ct);
        if (previous.Value != profile.WorkingImage) throw new InvalidOperationException("Рабочий образ изменился. Обновите подключение GitLab.");
        var rollback = profile.PendingImageChange;
        if (rollback is not null) throw new InvalidOperationException("Сначала проверьте результат предыдущего переключения.");
        await CoordinateGitLab(profile,transport,project,token,async operationCt =>
        {
            var current = await provider.ReadImageVariableAsync(project,token,"*",operationCt);
            if (current != previous) throw new IOException("Рабочий образ изменился во время ожидания.");
            var images = await Registry(profile,transport).ListImagesAsync(operationCt);
            var previousImage = images.FirstOrDefault(image => image.Reference == previous.Value)
                ?? throw new IOException("Предыдущий образ недоступен на сервере. Переключение остановлено.");
            var previousDigest = DigestFor(previousImage);
            if (await new ServerRegistry(transport,null,previous.Value,profile.DockerConfigPath).GetManifestDigestAsync(previous.Value,operationCt) != previousDigest)
                throw new IOException("Рабочий тег в registry изменился. Откат не гарантирован, переключение остановлено.");
            var candidate = images.FirstOrDefault(image => image.Reference == reference);
            var published = new ServerRegistry(transport,null,reference,profile.DockerConfigPath);
            if (candidate is null || candidate.Id != expectedId || DigestFor(candidate) != expectedDigest ||
                await published.GetManifestDigestAsync(reference,operationCt) != expectedDigest)
                throw new IOException("Опубликованный образ изменился. Переключение остановлено.");
            rollback = new(previous.Value,previousImage.Id,previousDigest,reference,expectedId,expectedDigest);
            if(Shell.Documents is not {} documents)throw new IOException("Откройте проект перед выбором образа.");
            await CheckImageCompatibilityAsync(()=>V8Ci.Gui.Docker.ImageCompatibility.CheckRemoteAsync(transport,expectedId,V8Ci.Gui.Docker.ImageCompatibility.RequiresEdt(documents),operationCt,profile.DockerConfigPath));
            var checkedTag=await transport.RunAsync("docker image inspect --format '{{.Id}}' -- "+ServerSsh.Quote(reference),operationCt);
            if(checkedTag.ExitCode!=0||checkedTag.Output.Trim()!=expectedId||await published.GetManifestDigestAsync(reference,operationCt)!=expectedDigest)
                throw new IOException("Образ изменился во время проверки. Рабочий образ не изменён.");
            SaveProfile(CurrentProfile(profile) with { PendingImageChange = rollback });
            await provider.WriteImageVariableAsync(project,token,previous,reference,operationCt);
        },ct,imageSwitch:true);
        SaveProfile(CurrentProfile(profile) with { WorkingImage = reference,RollbackImage = previous.Value,RollbackImageId = rollback!.PreviousId,
            RollbackImageDigest = rollback.PreviousDigest,PendingImageChange = null,ImageOperationId = null });
        ShowResult("GitLab использует новый CI-образ. Проверка в pipeline ожидается.");
        ShowCard();
    }

    private async Task RollBackImageAsync(ServerProfile profile,IServerSsh transport,CancellationToken ct)
    {
        if (profile.RollbackImage is not { } rollback || profile.WorkingImage is not { } active ||
            !Confirm($"Текущий образ: {active}\nВернуть: {rollback}", "Откатить CI-образ")) return;
        var (project,token) = await OpenProviderAsync(provider,profile,ct);
        var previous = await provider.ReadImageVariableAsync(project,token,"*",ct);
        if (previous.Value != active) throw new InvalidOperationException("Рабочий образ изменился. Обновите подключение GitLab.");
        var images = await Registry(profile,transport).ListImagesAsync(ct);
        var currentImage = images.FirstOrDefault(image => image.Reference == active);
        var candidate = images.FirstOrDefault(image => image.Reference == rollback)
            ?? await Registry(profile,transport).PullAsync(rollback,ct);
        if (currentImage is null || candidate is null || profile.RollbackImageId != candidate.Id || profile.RollbackImageDigest is null)
            throw new InvalidOperationException("Сохранённый образ для отката отсутствует или изменился.");
        var next = new PendingImageChange(active,currentImage.Id,DigestFor(currentImage),rollback,candidate.Id,profile.RollbackImageDigest);
        await CoordinateGitLab(profile,transport,project,token,async operationCt =>
        {
            var listed = await Registry(profile,transport).ListImagesAsync(operationCt);
            var restored = listed.FirstOrDefault(image => image.Reference == rollback)
                ?? await Registry(profile,transport).PullAsync(rollback,operationCt);
            if (restored is null || restored.Id != candidate.Id || DigestFor(restored) != next.NextDigest ||
                await new ServerRegistry(transport,null,rollback,profile.DockerConfigPath).GetManifestDigestAsync(rollback,operationCt) != next.NextDigest)
                throw new IOException("Образ для отката изменился во время ожидания.");
            SaveProfile(CurrentProfile(profile) with { PendingImageChange = next });
            await provider.WriteImageVariableAsync(project,token,previous,rollback,operationCt);
        },ct,imageSwitch:true);
        SaveProfile(CurrentProfile(profile) with { WorkingImage = rollback,RollbackImage = null,RollbackImageId = null,RollbackImageDigest = null,PendingImageChange = null });
        ShowResult("Предыдущий CI-образ восстановлен.");
        ShowCard();
    }

    internal static string DigestFor(ServerImage image)
    {
        var repository = image.Reference.Split('@',2)[0];
        var separator = repository.LastIndexOf(':');
        repository = separator > repository.LastIndexOf('/') ? repository[..separator] : repository;
        return image.Digests.FirstOrDefault(value => value.StartsWith(repository + "@sha256:",StringComparison.Ordinal))?.Split('@',2)[1]
            ?? throw new IOException("Не удалось подтвердить идентификатор образа в registry.");
    }

    private async Task ReviewMaintenanceAsync(ServerProfile profile,IServerSsh transport,CancellationToken ct)
    {
        var (project,token) = await OpenProviderAsync(provider,profile,ct);
        var pending = profile.PendingImageChange;
        GitLabImageVariable? current = null;
        var nextConfirmed=false;
        if (profile.PendingMaintenance is { ImageAccessOnly: true } browse)
        {
            if (browse.LockPath != MaintenanceLock(profile)) throw new InvalidOperationException("Запись блокировки не относится к этой операции.");
            _ = await provider.ReadImageVariableAsync(project,token,"*",ct);
            var ownership = new RemoteMaintenanceLock(transport,browse.LockPath,browse.Owner);
            if (await ownership.IsOwnedAsync(ct))
            {
                if(browse.RemotePublicationOperationId is {} remotePublication)
                    await new ServerImageBuild(transport,profile).RequireFinalizationIdleAsync(remotePublication,ct);
                else if(browse.LocalPublicationOperationId is {} localPublication)
                {
                    Shell.Operations.Refresh();
                    var publicationRecord=Shell.Operations.Records.SingleOrDefault(item=>item.Id==localPublication)
                        ??throw new IOException("Запись отправки недоступна. Завершение команды не подтверждено.");
                    if(publicationRecord.State!=V8Ci.Gui.Execution.OperationState.Failed &&
                        await V8Ci.Gui.Execution.OperationRecovery.InspectAsync(publicationRecord)!=V8Ci.Gui.Execution.ProcessObservation.Exited)
                        throw new IOException("Сначала дождитесь подтверждённого завершения отправки.");
                }
                else if (!Confirm("Убедитесь, что загрузка или удаление образа завершились, затем снимите блокировку операции.", "Завершить работу с образами")) return;
                await ownership.ReleaseAsync(ct);
            }
            else if (!await ownership.WasReleasedAsync(ct) && !await ownership.AbandonUnclaimedAsync(ct))
                throw new InvalidOperationException("Блокировка не принадлежит этой операции.");
            SaveProfile(profile with { PendingMaintenance = null });
            StatusText.Text = "Работа с образами доступна.";
            ShowCard();
            return;
        }
        async Task Verify(CancellationToken verifyCt)
        {
            if((profile.LocalImageDelivery?.DeliveryId??profile.ImageOperationId) is { } operation)
                await new ServerImageBuild(transport,profile).RequireFinalizationIdleAsync(operation,verifyCt);
            if (pending is null)
            {
                if (profile.PendingMaintenance is { ImageSwitch: true })
                {
                    await VerifyUnchangedWorkingImageAsync(provider,project,token,profile.WorkingImage,verifyCt);
                    return;
                }
                var binary = ServerSsh.Quote(ServerSsh.ValidateAbsolutePath(profile.BinaryPath));
                var manifest = ServerSsh.Quote(profile.BinaryPath + "-release.properties");
                var parent = profile.BinaryPath[..profile.BinaryPath.LastIndexOf('/')];
                var transactionLock = ServerSsh.Quote(parent + "/.v8-ci-install.lock");
                var result = await transport.RunAsync($"set -eu; if [ -f {transactionLock} ]; then exec 9<{transactionLock}; flock -n 9 || exit 75; fi; " +
                    $"actual=$(sha256sum -- {binary}); actual=${{actual%% *}}; grep -Fqx \"sha256=$actual\" {manifest}; printf '%s\\n' \"$actual\"",verifyCt);
                var actualHash = result.Output.Trim();
                var journal = profile.PendingMaintenance;
                if (result.ExitCode != 0 || (journal?.ExpectedBinaryHash is not null &&
                    actualHash != journal.ExpectedBinaryHash && actualHash != journal.PreviousBinaryHash))
                    throw new IOException("Текущий бинарник и манифест не удалось сверить. Runner остаётся в текущем состоянии.");
                return;
            }
            current = await provider.ReadImageVariableAsync(project,token,"*",verifyCt);
            var actual = (await Registry(profile,transport).ListImagesAsync(verifyCt)).FirstOrDefault(image => SameImageTag(image.Reference,current.Value));
            var valid = actual is not null && ((SameImageTag(current.Value,pending.NextReference) && actual.Id == pending.NextId &&
                (pending.NextDigest.Length==0 || DigestFor(actual) == pending.NextDigest)) ||
                (SameImageTag(current.Value,pending.PreviousReference) && actual.Id == pending.PreviousId && DigestFor(actual) == pending.PreviousDigest));
            var registryReference=actual is null?null:V8Ci.Gui.Docker.DockerResourceIdentity.NormalizeReference(actual.Reference);
            if (!valid || await new ServerRegistry(transport,null,registryReference,profile.DockerConfigPath).GetManifestDigestAsync(registryReference!,verifyCt) != DigestFor(actual!))
                throw new IOException("Не удалось подтвердить рабочий образ GitLab. Runner остаётся в текущем состоянии.");
            nextConfirmed=SameImageTag(current.Value,pending.NextReference) && actual!.Id==pending.NextId;
        }
        await Verify(ct);
        if (profile.PendingMaintenance is { } maintenance)
        {
            if (!Confirm("Состояние проверено. Подтвердите, что прежняя операция завершилась, чтобы восстановить состояние Runner и снять её блокировку.", "Завершить обслуживание")) return;
            await new GitLabMaintenance(provider,project,token,transport,MaintenanceLock(profile)).RecoverAsync(maintenance,Verify,ct);
        }
        if (pending is not null && nextConfirmed)
            profile = SameImageTag(pending.PreviousReference, pending.NextReference)
                ? profile with { WorkingImage = current!.Value, RollbackImage = null, RollbackImageId = null, RollbackImageDigest = null, ImageOperationId = null }
                : profile with { WorkingImage = current!.Value, RollbackImage = pending.PreviousReference,
                    RollbackImageId = pending.PreviousId, RollbackImageDigest = pending.PreviousDigest, ImageOperationId = null };
        SaveProfile(profile with { PendingMaintenance = null,PendingImageChange = null });
        inspection = await new ServerMaintenance(transport,profile.BinaryPath).InspectAsync(ct);
        ShowResult("Фактическое состояние проверено. Обслуживание завершено.");
        ShowCard();
    }
}
