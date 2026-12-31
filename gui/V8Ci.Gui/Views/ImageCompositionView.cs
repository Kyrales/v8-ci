using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using static V8Ci.Gui.Views.ServersView;

namespace V8Ci.Gui.Views;

// Shared presentation of component choices; no SSH, Docker processes or preference writes.
internal sealed class ImageCompositionView : StackPanel
{
    private readonly Func<RemoteImageInputs> readInputs;
    private readonly Action<RemoteImageBuildPlan,bool> setPaths;
    internal PasswordBox BasePassword { get; }
    internal event EventHandler? Changed;
    internal RemoteImageInputs ReadInputs() => readInputs();
    internal void SetServerPaths(RemoteImageBuildPlan layout,bool distributionsOnServer=true) => setPaths(layout,distributionsOnServer);

    internal ImageCompositionView(ServersView owner, RemoteImageInputs? saved, bool showServerPaths, RemoteImageInputs? draft = null,
        Func<IReadOnlyList<RemoteImageInputs>>? pathHistory = null)
    {
        var current = draft ?? saved ?? new RemoteImageInputs();
        var hasBase = saved is not null && (showServerPaths || File.Exists(saved.Base.LocalPath));
        var hasPlatform = saved is not null && (showServerPaths && saved.Platform.ExistingServerPath is not null || File.Exists(saved.Platform.LocalPath));
        var hasEdt = saved is not null && (saved.Edt is null || showServerPaths && saved.Edt.ExistingServerPath is not null || File.Exists(saved.Edt.LocalPath));
        var hasRunner = saved is not null && (showServerPaths || saved.RunnerCommit is not null || saved.RunnerFilePath is not null);
        Panel ImageSection(string title, string? hint = null) => owner.ImageSection(title, hint, this);
        TextBlock PathSummary(Panel panel, string location) => owner.PathSummary(panel, location);
        TextBlock ServerPath(Panel panel) => showServerPaths ? owner.ServerPath(panel) : new TextBlock();
        TextBox Input(Panel panel, string label, string value) => owner.Input(panel, label, value);
        var selectLocal=new Dictionary<TextBox,Action>();
        TextBox FileInput(Panel panel, string label, string value, string filter)
        {
            var field=owner.FileInput(panel,label,value,filter);
            var row=(DockPanel)field.Parent;
            var original=row.Children.OfType<Button>().Single(button=>AutomationProperties.GetName(button)=="Обзор… "+label);
            var browse=owner.Button("Обзор…",()=>
            {
                var dialog=new Microsoft.Win32.OpenFileDialog{Filter=(string)field.Tag,CheckFileExists=true};
                if(Path.IsPathFullyQualified(field.Text))
                {dialog.InitialDirectory=Path.GetDirectoryName(field.Text)??"";dialog.FileName=Path.GetFileName(field.Text);}
                if(dialog.ShowDialog(Window.GetWindow(this))!=true)return;
                if(selectLocal.TryGetValue(field,out var clear))clear();
                field.Text=dialog.FileName;
            });
            AutomationProperties.SetName(browse,"Обзор… "+label);
            DockPanel.SetDock(browse,Dock.Right);
            var index=row.Children.IndexOf(original);row.Children.RemoveAt(index);row.Children.Insert(index,browse);
            return field;
        }
        Button Button(string title, Action action) => owner.Button(title, action);
        var baseSection = ImageSection("Исходная база");
        var keepBase = hasBase && (draft is null || draft.Base.ExistingServerPath is not null);
        var baseMode = SourceOptions(baseSection, "Источник базы",
            ["Оставить текущий", "Для серверного режима — выгрузка .dt", "Для файлового режима — файловая база 1Cv8.1CD"],
            hasBase, keepBase ? 0 : current.BaseFormat == RemoteBaseFormat.File ? 2 : 1);
        RemoteBaseFormat BaseFormat() => baseMode.SelectedIndex == 0 ? saved!.BaseFormat :
            baseMode.SelectedIndex == 2 ? RemoteBaseFormat.File : RemoteBaseFormat.Dump;
        string BaseFilter() => BaseFormat() == RemoteBaseFormat.File ? "Файловая база|1Cv8.1CD" : "Выгрузка базы|*.dt";
        var baseCurrent = PathSummary(baseSection,"На ПК");
        var baseEditor = new StackPanel();
        var baseFile = FileInput(baseEditor, "Путь на ПК", current.Base.LocalPath, BaseFilter());
        baseSection.Children.Add(baseEditor);
        var baseLocation = ServerPath(baseSection);
        var baseDirectory=new BaseNameEditor(baseLocation,current.BaseName);
        if (showServerPaths) baseSection.Children.Add(baseDirectory);
        var credentials = new StackPanel();
        var baseLogin = Input(credentials, "Логин базы", current.BaseLogin);
        credentials.Children.Add(Text("Пароль базы"));
        var basePassword = new PasswordBox { Margin = new Thickness(0, 2, 0, 8) };
        AutomationProperties.SetName(basePassword, "Пароль базы");
        credentials.Children.Add(basePassword);
        baseSection.Children.Add(credentials);

        var platformSection = ImageSection("Платформа 1С", "Linux x64 · .run или ZIP");
        var platformMode = SourceOptions(platformSection, "Источник платформы", ["Оставить текущий", "Выбрать файл на ПК"],
            hasPlatform, draft is not null?1:hasPlatform ? 0 : 1);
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
            hasEdt, draft is not null?(current.Edt is null?2:1):hasEdt ? 0 : current.Edt is null ? 2 : 1);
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
        static bool HasRepositoryChoice(RemoteImageInputs? inputs) => inputs is not null &&
            !string.IsNullOrWhiteSpace(inputs.RunnerRepository) &&
            !string.IsNullOrWhiteSpace(inputs.RunnerRevision) && inputs.RunnerRevision != "local-file";
        var repositoryChoice = HasRepositoryChoice(current) ? current :
            HasRepositoryChoice(saved) ? saved! : new RemoteImageInputs
            {
                RunnerRepository = string.IsNullOrWhiteSpace(current.RunnerRepository)
                    ? RemoteImageInputs.DefaultRunnerRepository : current.RunnerRepository
            };
        var runnerMode = SourceOptions(runnerSection, "Источник v8-runner", ["Оставить текущий", "Изменить репозиторий или версию", "Выбрать файл на ПК"],
            hasRunner, draft is not null ? (current.RunnerFilePath is null ? 1 : 2) : hasRunner ? 0 : 1);
        var runnerEditor = new StackPanel();
        var runner = Input(runnerEditor, "Репозиторий", DisplayRepository(repositoryChoice.RunnerRepository));
        var openRepository = Button("↗", () =>
        {
            var url = (runnerMode.SelectedIndex == 0 ? saved!.RunnerRepository : runner.Text).Trim();
            if (!Uri.TryCreate(url, UriKind.Absolute, out var address) || address.Scheme != "https" || address.UserInfo.Length != 0)
                throw new ArgumentException("Укажите HTTPS-адрес репозитория.");
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(address.AbsoluteUri) { UseShellExecute = true });
        });
        openRepository.ToolTip = "Открыть репозиторий в браузере";
        openRepository.VerticalAlignment = VerticalAlignment.Bottom;
        openRepository.Margin = new Thickness(6, 0, 0, 8);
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
        var revisionEditor = new StackPanel();
        var revision = Input(revisionEditor, "Версия / ветка", repositoryChoice.RunnerRevision);
        runnerSection.Children.Add(revisionEditor);
        var repositoryMenu = new ContextMenu { PlacementTarget = runner,
            Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
        void AddRepository(string name, string url, string defaultRevision)
        {
            var option = new MenuItem { Header = name, ToolTip = url };
            option.Click += (_, _) =>
            {
                if (string.Equals(DisplayRepository(runner.Text.Trim().TrimEnd('/')), url, StringComparison.OrdinalIgnoreCase))
                    return;
                runner.Text = url;
                revision.Text = defaultRevision;
            };
            repositoryMenu.Items.Add(option);
        }
        AddRepository("Kyrales", DisplayRepository(RemoteImageInputs.DefaultRunnerRepository), "develop");
        AddRepository("IngvarConsulting", "https://github.com/IngvarConsulting/v8-runner-rust", "master");
        var repositoryPicker = Button("▼", () => repositoryMenu.IsOpen = true);
        StyleDropdown(repositoryPicker);
        repositoryPicker.Margin = new Thickness(6, 2, 0, 8);
        repositoryPicker.ContextMenu = repositoryMenu;
        repositoryPicker.ToolTip = "Выбрать репозиторий v8-runner";
        AutomationProperties.SetName(repositoryPicker, "Выбрать репозиторий v8-runner");
        runnerEditor.Children.Remove(runner);
        var repositoryInputRow = new DockPanel();
        DockPanel.SetDock(repositoryPicker, Dock.Right);
        repositoryInputRow.Children.Add(repositoryPicker);
        repositoryInputRow.Children.Add(runner);
        runnerEditor.Children.Add(repositoryInputRow);
        var runnerFileEditor = new StackPanel();
        var runnerFile = FileInput(runnerFileEditor, "Путь на ПК", current.RunnerFilePath ?? "",
            "Бинарник или архив v8-runner|v8-runner*;*.tar.gz|Все файлы|*");
        var runnerFileVersion = Text("");
        runnerFileEditor.Children.Add(runnerFileVersion);
        runnerSection.Children.Add(runnerFileEditor);
        CancellationTokenSource? runnerFileCheck = null;
        RemoteImageInputs? verifiedRunnerFile = null;
        var runnerLocation = ServerPath(runnerSection);
        RemoteImageInputs? selectedServerPlatform=draft?.Platform.ExistingServerPath is not null?draft:null,
            selectedServerEdt=draft?.Edt?.ExistingServerPath is not null?draft:null,
            selectedServerRunner=draft?.RunnerServerPath is not null?draft:null;
        RemoteImageInputs Read()
        {
            var format = BaseFormat();
            var keepingStoredRunner = runnerMode.SelectedIndex == 0 && saved!.RunnerFilePath is null;
            var repository = runner.Text.Trim();
            var branch = revision.Text.Trim();
            if (runnerMode.SelectedIndex != 1 && (repository.Length == 0 || branch.Length == 0 || branch == "local-file"))
            {
                repository = DisplayRepository(repositoryChoice.RunnerRepository);
                branch = repositoryChoice.RunnerRevision;
            }
            return new RemoteImageInputs
            {
                BaseFormat = format, Base = baseMode.SelectedIndex == 0 ? saved!.Base : new(baseFile.Text.Trim()),
                BaseUploadTarget = showServerPaths && baseMode.SelectedIndex != 0 &&
                    saved?.BaseFormat == format && saved.Base.ExistingServerPath is { } savedPath
                        ? new(savedPath, saved.Base.StorageScope) : null,
                Platform = platformMode.SelectedIndex == 0 ? saved!.Platform : selectedServerPlatform is {} remotePlatform&&
                    platform.Text==remotePlatform.Platform.LocalPath&&platformVersion.Text==remotePlatform.PlatformVersion?remotePlatform.Platform:new(platform.Text.Trim()),
                Edt = edtMode.SelectedIndex == 0 ? saved!.Edt : edtMode.SelectedIndex == 2 ? null : selectedServerEdt is {} remoteEdt&&
                    edtFile.Text==remoteEdt.Edt!.LocalPath&&edtVersion.Text==remoteEdt.EdtVersion?remoteEdt.Edt:new(edtFile.Text.Trim()),
                PlatformVersion = platformMode.SelectedIndex == 0 ? saved!.PlatformVersion : platformVersion.Text.Trim(),
                EdtVersion = edtMode.SelectedIndex == 0 ? saved!.EdtVersion : edtVersion.Text.Trim(),
                RunnerRepository = keepingStoredRunner ? saved!.RunnerRepository : repository,
                RunnerRevision = keepingStoredRunner ? saved!.RunnerRevision : branch,
                RunnerServerPath = RunnerSource()?.RunnerServerPath,
                RunnerLocalPath = RunnerSource()?.RunnerLocalPath,
                RunnerFilePath = runnerMode.SelectedIndex == 2 ? runnerFile.Text.Trim() : RunnerSource()?.RunnerFilePath,
                RunnerStorageScope = RunnerSource()?.RunnerStorageScope,
                RunnerCommit=RunnerSource()?.RunnerCommit,
                RunnerVersion=RunnerSource()?.RunnerVersion,
                RunnerSha256=RunnerSource()?.RunnerSha256,
                BaseLogin = format == RemoteBaseFormat.File ? baseLogin.Text : "",
                BaseName=baseDirectory.SelectedName,
                TargetRepository=current.TargetRepository,
                ServerWithoutInternet=current.ServerWithoutInternet,ImageFilesDirectory=current.ImageFilesDirectory
            };
        }
        RemoteImageInputs? RunnerSource()=>runnerMode.SelectedIndex==0?saved:
            runnerMode.SelectedIndex==2?verifiedRunnerFile:
            selectedServerRunner is {} choice&&runner.Text==DisplayRepository(choice.RunnerRepository)&&revision.Text==choice.RunnerRevision?choice:null;
        void Refresh()
        {
            baseDirectory.SelectFormat(BaseFormat());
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
            runnerEditor.Visibility = runnerMode.SelectedIndex == 1 ? Visibility.Visible : Visibility.Collapsed;
            revisionEditor.Visibility = runnerEditor.Visibility;
            runnerFileEditor.Visibility = runnerMode.SelectedIndex == 2 ? Visibility.Visible : Visibility.Collapsed;
            openRepository.Visibility = runnerMode.SelectedIndex == 2 || runnerMode.SelectedIndex == 0 && saved?.RunnerFilePath is not null
                ? Visibility.Collapsed : Visibility.Visible;
            runnerCurrent.Visibility = runnerMode.SelectedIndex == 0 ? Visibility.Visible : Visibility.Collapsed;
            runnerCurrent.Text = saved?.RunnerFilePath is { } savedRunnerFile
                ? "На ПК   " + savedRunnerFile + "\nВерсия   " + saved.RunnerVersion
                : "Репозиторий   " + DisplayRepository(saved?.RunnerRepository ?? "") + "\nВерсия / ветка   " + saved?.RunnerRevision;
            var inputs = Read();
            credentials.Visibility = inputs.BaseFormat == RemoteBaseFormat.File ? Visibility.Visible : Visibility.Collapsed;
            if (inputs.BaseFormat != RemoteBaseFormat.File) basePassword.Clear();
            Changed?.Invoke(this, EventArgs.Empty);
        }
        readInputs = Read;
        BasePassword = basePassword;
        setPaths = (layout,distributionsOnServer) =>
        {
            if (!showServerPaths) return;
            baseDirectory.Visibility=distributionsOnServer?Visibility.Visible:Visibility.Collapsed;
            if(!distributionsOnServer)
            {
                var selected=Read();
                foreach(var (block,path) in new[]{(baseLocation,selected.Base.ExistingServerPath),(platformLocation,selected.Platform.ExistingServerPath),
                    (edtLocation,selected.Edt?.ExistingServerPath),(runnerLocation,selected.RunnerServerPath)})
                {
                    block.Text=path??"";
                    block.ToolTip=path is null?null:"Сохранённый файл будет использован для сборки на ПК: "+path;
                    ((FrameworkElement)block.Parent).Visibility=path is null?Visibility.Collapsed:Visibility.Visible;
                }
                return;
            }
            foreach(var block in new[]{baseLocation,platformLocation,runnerLocation})((FrameworkElement)block.Parent).Visibility=Visibility.Visible;
            baseDirectory.SetPath(layout.BasePath,Read().BaseFormat);
            platformLocation.Text = layout.PlatformPath;
            edtLocation.Text = layout.EdtPath ?? "";
            runnerLocation.Text = layout.RunnerPath;
            baseLocation.ToolTip = Read().Base.ExistingServerPath is null ? "Файл будет скопирован с ПК: " + Read().Base.LocalPath + "\n" + layout.BasePath : layout.BasePath;
            platformLocation.ToolTip = Read().Platform.ExistingServerPath is null ? "Файл будет скопирован с ПК: " + Read().Platform.LocalPath + "\n" + layout.PlatformPath : layout.PlatformPath;
            edtLocation.ToolTip = Read().Edt is { ExistingServerPath: null } edt ? "Файл будет скопирован с ПК: " + edt.LocalPath + "\n" + layout.EdtPath : layout.EdtPath;
            ((FrameworkElement)edtLocation.Parent).Visibility = layout.EdtPath is null ? Visibility.Collapsed : Visibility.Visible;

        };
        baseMode.SelectionChanged += (_, _) =>
        {
            baseFile.Tag = BaseFilter();
            Refresh();
        };
        foreach (var mode in new[] { platformMode, edtMode, runnerMode }) mode.SelectionChanged += (_, _) => Refresh();
        foreach (var field in new[] { baseFile, platform, edtFile, platformVersion, edtVersion, runner, revision }) field.TextChanged += (_, _) => Refresh();
        baseDirectory.Changed = Refresh;
        selectLocal[platform]=()=>{selectedServerPlatform=null;platformMode.SelectedIndex=1;Refresh();};
        selectLocal[edtFile]=()=>{selectedServerEdt=null;edtMode.SelectedIndex=1;Refresh();};
        platform.TextChanged+=(_,_)=>{selectedServerPlatform=null;Refresh();};
        platformVersion.TextChanged+=(_,_)=>{selectedServerPlatform=null;Refresh();};
        edtFile.TextChanged+=(_,_)=>{selectedServerEdt=null;Refresh();};
        edtVersion.TextChanged+=(_,_)=>{selectedServerEdt=null;Refresh();};
        runner.TextChanged+=(_,_)=>{selectedServerRunner=null;Refresh();};
        revision.TextChanged+=(_,_)=>{selectedServerRunner=null;Refresh();};
        async Task CheckRunnerFileAsync()
        {
            runnerFileCheck?.Cancel();
            using var check = new CancellationTokenSource();
            runnerFileCheck = check;
            verifiedRunnerFile = null;
            var file = runnerFile.Text.Trim();
            runnerFileVersion.Text = "";
            Refresh();
            try
            {
                if (runnerMode.SelectedIndex != 2 || file.Length == 0) return;
                runnerFileVersion.Text = "Проверка файла…";
                using var prepared = await RunnerReleaseDownload.PrepareLocalAsync(file, check.Token);
                if (check.IsCancellationRequested) return;
                verifiedRunnerFile = new RemoteImageInputs {
                    RunnerFilePath = file, RunnerVersion = prepared.Version, RunnerSha256 = prepared.Sha256
                };
                runnerFileVersion.Text = "Версия   " + prepared.Version;
                Refresh();
            }
            catch (OperationCanceledException) when (check.IsCancellationRequested) { }
            catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
            {
                if (!check.IsCancellationRequested) runnerFileVersion.Text = error.Message;
            }
            finally
            {
                if (ReferenceEquals(runnerFileCheck, check)) runnerFileCheck = null;
            }
        }
        runnerFile.TextChanged += async (_, _) => await CheckRunnerFileAsync();
        runnerMode.SelectionChanged += async (_, _) => await CheckRunnerFileAsync();
        selectLocal[runnerFile] = () => runnerMode.SelectedIndex = 2;
        void AddSavedPaths(TextBox field, ImageInputKind kind, string label, Action<SavedImagePath> select)
        {
            Button? button = null;
            button = Button("▼", () =>
            {
                var inputs = (saved is null ? Array.Empty<RemoteImageInputs>() : new[] { saved })
                    .Concat((pathHistory ?? owner.ReadSavedImageInputs)());
                var menu = new ContextMenu { MaxHeight = 360, MaxWidth = 900, PlacementTarget = field,
                    Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom };
                foreach (var item in SavedImagePaths.Collect(inputs, kind, kind == ImageInputKind.Base ? BaseFormat() : null))
                {
                    var caption = item.BaseLogin switch
                    {
                        null => item.Path,
                        "" => item.Path + " · без логина",
                        var login => item.Path + " · логин: " + login
                    };
                    var option = new MenuItem { Header = new TextBlock { Text = caption, TextTrimming = TextTrimming.CharacterEllipsis },
                        ToolTip = caption + (item.Version is { Length: > 0 } version ? "\nВерсия: " + version : "") };
                    option.Click += (_, _) => select(item); menu.Items.Add(option);
                }
                if (menu.Items.Count == 0) menu.Items.Add(new MenuItem { Header = "Нет сохранённых путей", IsEnabled = false });
                button!.ContextMenu = menu; menu.IsOpen = true;
            });
            StyleDropdown(button);
            button.ToolTip = "Выбрать сохранённый путь: " + label;
            AutomationProperties.SetName(button, "Сохранённые пути: " + label);
            var row = (DockPanel)field.Parent;
            DockPanel.SetDock(button, Dock.Right); row.Children.Insert(row.Children.IndexOf(field), button);
        }
        AddSavedPaths(baseFile, ImageInputKind.Base, "Исходная база", item =>
        {
            if (baseMode.SelectedIndex > 0 && SavedImagePaths.MatchesBaseFormat(item.Path, BaseFormat()))
            {
                basePassword.Clear();
                baseLogin.Text = item.BaseLogin ?? "";
                baseFile.Text = item.Path;
                Refresh();
            }
        });
        AddSavedPaths(platform, ImageInputKind.Platform, "Платформа 1С", item =>
        { selectLocal[platform](); platformVersion.Text = item.Version ?? ""; platform.Text = item.Path; });
        AddSavedPaths(edtFile, ImageInputKind.Edt, "EDT", item =>
        { selectLocal[edtFile](); edtVersion.Text = item.Version ?? ""; edtFile.Text = item.Path; });
        AddSavedPaths(runnerFile, ImageInputKind.Runner, "v8-runner", item =>
        {
            if (runnerMode.SelectedIndex == 2 && runnerFile.Text == item.Path)
                _ = CheckRunnerFileAsync();
            else
            {
                selectLocal[runnerFile]();
                runnerFile.Text = item.Path;
            }
        });
        Refresh();
        if (runnerMode.SelectedIndex == 2) _ = CheckRunnerFileAsync();
    }

    private static void StyleDropdown(Button button)
    {
        button.Width = 34;
        button.Padding = new Thickness(0);
        button.HorizontalContentAlignment = HorizontalAlignment.Center;
        button.VerticalContentAlignment = VerticalAlignment.Center;
        var arrow = new System.Windows.Shapes.Path
        {
            Data = System.Windows.Media.Geometry.Parse("M 0,0 L 4,4 L 8,0"),
            Width = 10, Height = 6, Stretch = System.Windows.Media.Stretch.Fill,
            StrokeThickness = 1.5,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center
        };
        arrow.SetResourceReference(System.Windows.Shapes.Shape.StrokeProperty, "TextBrush");
        button.Content = arrow;
    }
}
