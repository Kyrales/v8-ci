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

    private async Task ShowImageBuild(ServerProfile profile, IServerSsh transport, CancellationToken ct)
    {
        Shell.ServersPageTitle = "Обновить CI-образ";
        ServerToolbar.Visibility = Visibility.Collapsed;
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
        ContentPanel.Children.Add(Text(profile.Name + " · Сборка на сервере"));
        var steps = Text("Состав образа → Проверка");
        steps.FontWeight = FontWeights.SemiBold;
        steps.Margin = new Thickness(0, 10, 0, 6);
        ContentPanel.Children.Add(steps);
        var saved = profile.ImageInputs;
        var current = imageDrafts.GetValueOrDefault(profile.Id) ?? saved ?? new RemoteImageInputs();
        var baseSection = ImageSection("Исходная база");
        var baseMode = SourceOptions(baseSection, "Источник базы", ["Оставить текущий", "Выгрузка .dt", "Файловая база 1Cv8.1CD"],
            saved is not null, saved is not null ? 0 : current.BaseFormat == RemoteBaseFormat.File ? 2 : 1);
        var baseCurrent = PathSummary(baseSection,"На ПК");
        var baseEditor = new StackPanel();
        var baseFile = FileInput(baseEditor, "Путь на ПК", current.Base.LocalPath, "Исходная база|*.dt;*.1cd|Все файлы|*");
        baseSection.Children.Add(baseEditor);
        var baseLocation = ServerPath(baseSection);
        var baseDirectory=new BaseNameEditor(baseLocation,current.BaseName);
        baseSection.Children.Add(baseDirectory);
        var credentials = new StackPanel();
        var baseLogin = Input(credentials, "Логин базы", current.BaseLogin);
        credentials.Children.Add(Text("Пароль базы"));
        var basePassword = new PasswordBox { Margin = new Thickness(0, 2, 0, 8) };
        AutomationProperties.SetName(basePassword, "Пароль базы");
        credentials.Children.Add(basePassword);
        baseSection.Children.Add(credentials);

        var platformSection = ImageSection("Платформа 1С", "Linux x64 · .run или ZIP");
        var platformMode = SourceOptions(platformSection, "Источник платформы", ["Оставить текущий", "Выбрать файл на ПК"],
            saved is not null, saved is not null ? 0 : 1);
        var platformCurrent = PathSummary(platformSection,"На ПК");
        var platformCurrentVersion = Text("");
        platformSection.Children.Add(platformCurrentVersion);
        var platformEditor = new StackPanel();
        var platform = FileInput(platformEditor, "Путь на ПК", current.Platform.LocalPath, "Linux установщик|*.run;*.zip|Все файлы|*");
        var platformVersion = Input(platformEditor, "Версия платформы 1С", current.PlatformVersion);
        platformSection.Children.Add(platformEditor);
        var platformLocation = ServerPath(platformSection);

        var edtSection = ImageSection("EDT", "Offline Linux x64 · .tar.gz");
        var edtMode = SourceOptions(edtSection, "Источник EDT", ["Оставить текущий", "Выбрать файл на ПК", "Без EDT"],
            saved is not null, saved is not null ? 0 : current.Edt is null ? 2 : 1);
        var edtCurrent = PathSummary(edtSection,"На ПК");
        var edtCurrentVersion = Text("");
        edtSection.Children.Add(edtCurrentVersion);
        var edtEditor = new StackPanel();
        var edtFile = FileInput(edtEditor, "Путь на ПК", current.Edt?.LocalPath ?? "", "Архив EDT|*.tar.gz|Все файлы|*");
        var edtVersion = Input(edtEditor, "Версия EDT", current.EdtVersion);
        edtSection.Children.Add(edtEditor);
        var edtLocation = ServerPath(edtSection);

        var runnerSection = ImageSection("v8-runner");
        static string DisplayRepository(string value) => value.TrimEnd('/').EndsWith(".git", StringComparison.OrdinalIgnoreCase)
            ? value.TrimEnd('/')[..^4] : value;
        var runnerMode = SourceOptions(runnerSection, "Источник v8-runner", ["Оставить текущий", "Изменить репозиторий или версию"],
            saved is not null, saved is not null ? 0 : 1);
        var runnerEditor = new StackPanel();
        var runner = Input(runnerEditor, "Репозиторий", DisplayRepository(current.RunnerRepository));
        var openRepository = Button("↗", () =>
        {
            var url = (runnerMode.SelectedIndex == 0 ? saved!.RunnerRepository : runner.Text).Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != "https" || address.UserInfo.Length != 0)
                throw new ArgumentException("Укажите HTTPS-адрес репозитория.");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        });
        openRepository.ToolTip = "Открыть репозиторий в браузере";
        openRepository.VerticalAlignment = VerticalAlignment.Center;
        AutomationProperties.SetName(openRepository, "Открыть репозиторий v8-runner в браузере");
        var repositoryRow = new DockPanel();
        DockPanel.SetDock(openRepository, Dock.Right);
        repositoryRow.Children.Add(openRepository);
        var runnerFields = new StackPanel();
        var runnerCurrent = Text("");
        runnerFields.Children.Add(runnerCurrent);
        runnerFields.Children.Add(runnerEditor);
        repositoryRow.Children.Add(runnerFields);
        runnerSection.Children.Add(repositoryRow);
        var revision = Input(runnerEditor, "Версия / ветка", current.RunnerRevision);
        var runnerLocation = ServerPath(runnerSection);
        var id = Guid.NewGuid();
        var service = new ServerImageBuild(transport, profile);
        ImageRegistryEditor? destination=null;

        RemoteImageInputs ReadInputs()
        {
            var format = baseMode.SelectedIndex == 0 ? saved!.BaseFormat : baseMode.SelectedIndex == 2 ? RemoteBaseFormat.File : RemoteBaseFormat.Dump;
            return new RemoteImageInputs
            {
                BaseFormat = format, Base = baseMode.SelectedIndex == 0 ? saved!.Base : new(baseFile.Text.Trim()),
                Platform = platformMode.SelectedIndex == 0 ? saved!.Platform : new(platform.Text.Trim()),
                Edt = edtMode.SelectedIndex == 0 ? saved!.Edt : edtMode.SelectedIndex == 2 ? null : new(edtFile.Text.Trim()),
                PlatformVersion = platformMode.SelectedIndex == 0 ? saved!.PlatformVersion : platformVersion.Text.Trim(),
                EdtVersion = edtMode.SelectedIndex == 0 ? saved!.EdtVersion : edtVersion.Text.Trim(),
                RunnerRepository = runnerMode.SelectedIndex == 0 ? saved!.RunnerRepository : runner.Text.Trim(),
                RunnerRevision = runnerMode.SelectedIndex == 0 ? saved!.RunnerRevision : revision.Text.Trim(),
                RunnerServerPath = runnerMode.SelectedIndex == 0 ? saved!.RunnerServerPath : null,
                RunnerStorageScope = runnerMode.SelectedIndex == 0 ? saved!.RunnerStorageScope : null,
                RunnerCommit=runnerMode.SelectedIndex==0?saved!.RunnerCommit:null,
                RunnerVersion=runnerMode.SelectedIndex==0?saved!.RunnerVersion:null,
                RunnerSha256=runnerMode.SelectedIndex==0?saved!.RunnerSha256:null,
                BaseLogin = format == RemoteBaseFormat.File ? baseLogin.Text : "",
                BaseName=baseDirectory.SelectedName,
                TargetRepository=ServerImageTarget.QualifiedRepository(profile),
                ServerWithoutInternet=profile.ServerWithoutInternet,ImageFilesDirectory=profile.ImageFilesDirectory
            };
        }
        void Refresh()
        {
            baseDirectory.SelectFormat(baseMode.SelectedIndex==0?saved!.BaseFormat:baseMode.SelectedIndex==2?RemoteBaseFormat.File:RemoteBaseFormat.Dump);
            baseEditor.Visibility = baseMode.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            ((FrameworkElement)baseCurrent.Parent).Visibility = baseMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            baseCurrent.Text = saved?.Base.LocalPath ?? "";
            platformEditor.Visibility = platformMode.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            ((FrameworkElement)platformCurrent.Parent).Visibility = platformMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            platformCurrent.Text = saved?.Platform.LocalPath ?? "";
            platformCurrentVersion.Visibility = platformMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            platformCurrentVersion.Text = "Версия   " + saved?.PlatformVersion;
            edtEditor.Visibility = edtMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            ((FrameworkElement)edtCurrent.Parent).Visibility = edtMode.SelectedIndex == 0 && saved?.Edt is not null ? Visibility.Visible : Visibility.Collapsed;
            edtCurrent.Text = saved?.Edt?.LocalPath ?? "";
            edtCurrentVersion.Visibility = edtMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            edtCurrentVersion.Text = saved?.Edt is null ? "Без EDT" : "Версия   " + saved.EdtVersion;
            runnerEditor.Visibility = runnerMode.SelectedIndex == 0 ? Visibility.Collapsed : Visibility.Visible;
            runnerCurrent.Visibility = runnerMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            runnerCurrent.Text = "Репозиторий   " + DisplayRepository(saved?.RunnerRepository ?? "")
                + "\nВерсия / ветка   " + saved?.RunnerRevision;
            var inputs = ReadInputs();
            credentials.Visibility = inputs.BaseFormat == RemoteBaseFormat.File ? Visibility.Visible : Visibility.Collapsed;
            if (inputs.BaseFormat != RemoteBaseFormat.File) basePassword.Clear();
            RemoteImageBuildPlan layout;
            try {layout=service.Describe(id,inputs);}
            catch(ArgumentException)
            {
                destination?.SetReference(ServerImageTarget.Registry(profile),"/"+ServerImageTarget.Repository(profile)+": укажите версии");
                return;
            }
            var slash=layout.Reference.IndexOf('/');
            destination?.SetReference(layout.Reference[..slash],layout.Reference[slash..]);
            baseDirectory.SetPath(layout.BasePath,inputs.BaseFormat);
            platformLocation.Text = layout.PlatformPath;
            edtLocation.Text = layout.EdtPath ?? "";
            runnerLocation.Text = layout.RunnerPath;
            baseLocation.ToolTip = inputs.Base.ExistingServerPath is null ? "Файл будет скопирован с ПК: " + inputs.Base.LocalPath + "\n" + layout.BasePath : layout.BasePath;
            platformLocation.ToolTip = inputs.Platform.ExistingServerPath is null ? "Файл будет скопирован с ПК: " + inputs.Platform.LocalPath + "\n" + layout.PlatformPath : layout.PlatformPath;
            edtLocation.ToolTip = inputs.Edt is { ExistingServerPath: null } edt ? "Файл будет скопирован с ПК: " + edt.LocalPath + "\n" + layout.EdtPath : layout.EdtPath;
            ((FrameworkElement)edtLocation.Parent).Visibility = layout.EdtPath is null ? Visibility.Collapsed : Visibility.Visible;
        }
        baseMode.SelectionChanged += (_,_) =>
        {
            baseFile.Tag = baseMode.SelectedIndex == 2 ? "Файловая база|1Cv8.1CD|Все файлы|*" : "Выгрузка базы|*.dt|Все файлы|*";
            Refresh();
        };
        foreach (var mode in new[] { platformMode, edtMode, runnerMode }) mode.SelectionChanged += (_, _) => Refresh();
        destination=new ImageRegistryEditor("Итоговый образ",ServerImageTarget.Registry(profile),"",value=>
        {
            RequireRegistryEditable(profile);
            SaveProfile(profile=CurrentProfile(profile) with {Registry=value,ImageRepository=profile.ImageRepository});
            service=new ServerImageBuild(transport,profile);Refresh();return Task.CompletedTask;
        });
        ContentPanel.Children.Add(destination);
        foreach (var field in new[] { baseFile, platformVersion, edtVersion, revision }) field.TextChanged += (_,_) => Refresh();
        baseDirectory.Changed=Refresh;
        Refresh();
        var check = Button("Проверить состав", () =>
        {
            var inputs = ReadInputs();
            var preview = service.Preview(id, inputs);
            imageDrafts[profile.Id] = inputs;
            var form = ContentPanel.Children.Cast<UIElement>().ToArray();
            ContentPanel.Children.Clear();
            ContentPanel.Children.Add(Text(profile.Name + " · Проверка состава"));
            AddImageSummary("Исходная база", inputs.Base.LocalPath, preview.BasePath);
            AddImageSummary("Платформа 1С", inputs.Platform.LocalPath, preview.PlatformPath);
            if (inputs.Edt is null) ContentPanel.Children.Add(Row("EDT", "Без EDT"));
            else AddImageSummary("EDT", inputs.Edt.LocalPath, preview.EdtPath!);
            ContentPanel.Children.Add(Row("v8-runner", DisplayRepository(inputs.RunnerRepository) + " · " + inputs.RunnerRevision));
            ServerPath(ContentPanel).Text = preview.RunnerPath;
            ContentPanel.Children.Add(Row("Новый образ", preview.Reference));
            var transferred = new[] { inputs.Base, inputs.Platform, inputs.Edt }.OfType<RemoteImageInput>()
                .Where(file => file.ExistingServerPath is null && File.Exists(file.LocalPath)).Sum(file => new FileInfo(file.LocalPath).Length);
            ContentPanel.Children.Add(Text($"Выбраны локальные файлы: {transferred:N0} байт. Неизменившиеся файлы повторно не передаются."));
            if (preview.ActivationUnavailableReason is { } reason) ContentPanel.Children.Add(Text(reason));
            var build = Button("Собрать на сервере", async () =>
            {
                if (!Confirm($"Скопировать выбранные файлы и собрать {preview.Reference} на {profile.Name}?", "Собрать CI-образ")) return;
                var missing = await service.VerifyInputsAsync(inputs, ct);
                if (missing.Length > 0) throw new IOException("Выберите файл на ПК для повторной передачи: " + string.Join(", ", missing));
                await service.EnsureStorageAsync(inputs, ct);
                SaveProfile(profile = CurrentProfile(profile) with { ImageOperationId = id, PendingImageInputs = inputs,ImageRepository=profile.ImageRepository });
                var password = basePassword.Password;
                basePassword.Clear();
                var progressView=new RemoteImageBuildProgressView(preview.Reference,inputs.ServerWithoutInternet,preview.RequiresPush);
                ContentPanel.Children.Clear();
                ContentPanel.Children.Add(progressView);
                if(inputs.ServerWithoutInternet)AddImageSummary("Каталог файлов для образа",inputs.ImageFilesDirectory,"/srv/v8-ci/offline-cache");
                StatusText.Text = "Подготовка файлов на сервере.";
                try { await service.BuildAsync(id, inputs, password, ct,
                    new Progress<string>(value =>
                    {
                        if(ct.IsCancellationRequested || !ContentPanel.Children.Contains(progressView)) return;
                        StatusText.Text=value;
                        progressView.Message(value);
                    }),new Progress<RemoteImageTransferProgress>(value=>
                    {
                        if(!ct.IsCancellationRequested && ContentPanel.Children.Contains(progressView)) progressView.Transfer(value);
                    }),new Progress<OfflinePreparationProgress>(value=>
                    {
                        if(!ct.IsCancellationRequested && ContentPanel.Children.Contains(progressView))progressView.Preparation(value);
                    })); }
                catch (Exception)
                {
                    if (!ct.IsCancellationRequested) await ShowBuildStatusAsync(profile, transport, id, ct);
                    throw;
                }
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
        ContentPanel.Children.Add(Buttons(check, Button("Назад", () => { basePassword.Clear(); ShowCard(); })));
        await Task.CompletedTask;
    }

    private Panel ImageSection(string title, string? hint = null)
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
        ContentPanel.Children.Add(border);
        return body;
    }

    private TextBlock ServerPath(Panel panel) => PathSummary(panel,"На сервере");

    private TextBlock PathSummary(Panel panel, string location)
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

    private static ComboBox SourceOptions(Panel panel, string label, IReadOnlyList<string> values, bool hasCurrent, int selection)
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
                Button("Вернуться к составу",() => { SaveProfile(profile with { ImageOperationId = null }); ShowCard(); })));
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
                var before=result;
                PendingImageChange? replacement=null;
                async Task Finalize(CancellationToken cancel)
                {
                    result=await finalizer.FinalizeAsync(before,composition,cancel,async previous=>
                    {
                        if(profile.CiProvider!="GitLab" || profile.WorkingImage!=target) return;
                        if(previous.Length==0) throw new IOException("Не найден digest прежнего рабочего образа. Замена остановлена.");
                        var images=await Registry(profile,transport).ListImagesAsync(cancel);
                        var old=images.SingleOrDefault(image=>image.Reference==target) ?? throw new IOException("Рабочий образ отсутствует на сервере.");
                        var digest=previous.Split('@',2)[1];
                        if(DigestFor(old)!=digest) throw new IOException("Локальный рабочий образ отличается от registry.");
                        replacement=new(target,old.Id,digest,target,before.ImageId!,before.Digest ?? "");
                        SaveProfile(CurrentProfile(profile) with {PendingImageChange=replacement});
                    });
                    if(result.Reference==target && !result.Verified) throw new IOException("Итоговый тег не прошёл проверку.");
                    if(replacement is not null && result.Reference==target)
                    {
                        replacement=replacement with {NextDigest=result.Digest!};
                        SaveProfile(CurrentProfile(profile) with {PendingImageChange=replacement});
                    }
                }
                if(profile.CiProvider=="GitLab" && finalizer.Preview(operation,composition).RequiresPush) await CoordinateGitLab(profile,transport,Finalize,ct,imageSwitch:true);
                else await Finalize(ct);
                profile=CurrentProfile(profile);
                if(replacement is not null)
                {
                    if(result.Reference==target)
                        profile=profile with {RollbackImage=target[..target.LastIndexOf(':')]+"@"+replacement.PreviousDigest,
                            RollbackImageId=replacement.PreviousId,RollbackImageDigest=replacement.PreviousDigest};
                    SaveProfile(profile=profile with {PendingImageChange=null});
                }
                if(result.Reference!=target) result=result with {Status="failed",Stage="publish",Verified=false};
                ContentPanel.Children.Clear();
            }
        }
        var snapshot=profile.PendingImageInputs??profile.ImageInputs;
        var displayPlan=snapshot is null?null:new ServerImageBuild(transport,profile).Describe(operation,ServerImageBuild.OperationInputs(result,snapshot));
        var reuse=result.Status is "running" or "staging"&&displayedImageOperation==operation&&displayedImageProgress is not null&&ContentPanel.Children.Contains(displayedImageProgress);
        var progressView=reuse?displayedImageProgress!:new RemoteImageBuildProgressView(displayPlan?.Reference??result.Reference,snapshot?.ServerWithoutInternet??false,
            displayPlan?.RequiresPush??false);
        if(result.Verified || result.Status=="failed")ShowResult(result.Verified?"CI-образ собран и проверен.":"Сборка образа завершилась ошибкой.",result.Verified);
        else StatusText.Text="";
        progressView.Update(result.Stage,result.Status=="staging"?"Передача файлов не завершена. Состояние можно восстановить после подключения.":
            result.Status=="failed"?"Подробности ошибки в журнале ниже.":result.Stage=="save-inputs"?"Сохранение файлов на сервере":"",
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
            if(profile.LastBuiltImage!=result.Reference) SaveProfile(profile=CurrentProfile(profile) with {LastBuiltImage=result.Reference});
            if (profile.PendingImageInputs is { } pending)
            {
                pending=ServerImageBuild.OperationInputs(result,pending) with
                {RunnerCommit=result.RunnerCommit,RunnerVersion=result.RunnerVersion,RunnerSha256=result.RunnerSha256};
                var previous = new ServerImageBuild(transport,profile).Preview(operation,pending);
                SaveProfile(profile = profile with { ImageInputs = previous.Promote(pending), PendingImageInputs = null });
                imageDrafts.Remove(profile.Id);
            }
            await RefreshImageCount(profile,transport,ct);
            var activationInputs=profile.ImageInputs is { } stored?ServerImageBuild.OperationInputs(result,stored):null;
            var canActivate=activationInputs is not null && new ServerImageBuild(transport,profile).Preview(operation,activationInputs).IsActivationEligible;
            if (profile.CiProvider == "GitLab" && profile.WorkingImage is not null && result.IsActivationEligible && canActivate && profile.PendingImageChange is null && result.Reference!=profile.WorkingImage)
            {
                ContentPanel.Children.Add(Row("Сейчас в GitLab",profile.WorkingImage));
                ContentPanel.Children.Add(Row("Новый образ",result.Reference,Button("Использовать в GitLab",
                    () => ActivateImageAsync(profile,transport,result.Reference,result.ImageId,result.Digest,ct))));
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
                if (!Confirm("Убедитесь, что загрузка или удаление образа завершились, затем снимите блокировку операции.", "Завершить работу с образами")) return;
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
            if(pending is not null && profile.ImageOperationId is { } operation)
                await new ServerImageBuild(transport,profile).RequireFinalizationIdleAsync(operation,verifyCt);
            if (pending is null)
            {
                if (profile.PendingMaintenance is { ImageSwitch: true })
                {
                    var active = await provider.ReadImageVariableAsync(project,token,"*",verifyCt);
                    if (active.Value != profile.WorkingImage) throw new IOException("Рабочий образ GitLab изменился. Нужна ручная сверка.");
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
            var actual = (await Registry(profile,transport).ListImagesAsync(verifyCt)).FirstOrDefault(image => image.Reference == current.Value);
            var valid = actual is not null && ((current.Value == pending.NextReference && actual.Id == pending.NextId &&
                (pending.NextDigest.Length==0 || DigestFor(actual) == pending.NextDigest)) ||
                (current.Value == pending.PreviousReference && actual.Id == pending.PreviousId && DigestFor(actual) == pending.PreviousDigest));
            if (!valid || await new ServerRegistry(transport,null,current.Value,profile.DockerConfigPath).GetManifestDigestAsync(current.Value,verifyCt) != DigestFor(actual!))
                throw new IOException("Не удалось подтвердить рабочий образ GitLab. Runner остаётся в текущем состоянии.");
            nextConfirmed=current.Value==pending.NextReference && actual!.Id==pending.NextId;
        }
        await Verify(ct);
        if (profile.PendingMaintenance is { } maintenance)
        {
            if (!Confirm("Состояние проверено. Подтвердите, что прежняя операция завершилась, чтобы восстановить состояние Runner и снять её блокировку.", "Завершить обслуживание")) return;
            await new GitLabMaintenance(provider,project,token,transport,MaintenanceLock(profile)).RecoverAsync(maintenance,Verify,ct);
        }
        if (pending is not null && nextConfirmed)
            profile = profile with { WorkingImage = pending.NextReference,RollbackImage = pending.PreviousReference==pending.NextReference
                    ? pending.PreviousReference[..pending.PreviousReference.LastIndexOf(':')]+"@"+pending.PreviousDigest : pending.PreviousReference,
                RollbackImageId = pending.PreviousId,RollbackImageDigest = pending.PreviousDigest,ImageOperationId = null };
        SaveProfile(profile with { PendingMaintenance = null,PendingImageChange = null });
        inspection = await new ServerMaintenance(transport,profile.BinaryPath).InspectAsync(ct);
        ShowResult("Фактическое состояние проверено. Обслуживание завершено.");
        ShowCard();
    }
}
