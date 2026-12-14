using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using Microsoft.Win32;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Views;
using V8Ci.Gui.Security;
using System.Windows.Threading;

namespace V8Ci.Gui.Shell;

public partial class MainWindow : Window
{
    private readonly ProjectCatalog catalog;
    public ObservableCollection<ProjectIdentity> Projects => catalog.Projects;
    public ShellViewModel Model { get; }
    private void ShowServerRunMode(object sender, RoutedEventArgs e) => Model.ShowServerRunMode();
    private bool closeConfirmed;
    private bool closeWaiting;
    private readonly Func<bool> confirmCloseWithRecordedOperations;
    private readonly DispatcherTimer operationTimer = new() { Interval = TimeSpan.FromSeconds(2) };

    public MainWindow() : this(new ShellViewModel(), new ProjectCatalog()) { }
    private async void OpenHistoryResults(object sender, EventArgs args)
    { if (Model.History?.Selected is { } entry) await Model.OpenHistoryResultsAsync(entry, CancellationToken.None); }
    private void BackToHistory(object sender, EventArgs args) => Model.ReturnToHistory();
    private async void RepeatHistory(object sender, EventArgs args)
    {
        var entry = sender is HistoryView ? Model.History?.Selected : Model.RunDisplay?.HistoryResult;
        if (entry is not null) await Model.RepeatHistoryAsync(entry, CancellationToken.None);
    }
    public MainWindow(ShellViewModel model, ProjectCatalog catalog, Func<bool>? confirmCloseWithRecordedOperations = null)
    {
        this.catalog = catalog;
        Model = model;
        this.confirmCloseWithRecordedOperations = confirmCloseWithRecordedOperations ?? (() => MessageBox.Show(this,
            "В реестре остались операции, которыми это окно уже не управляет. Закрыть приложение?\n\nЗаписи операций и сведения о занятых ресурсах сохранятся для проверки при следующем запуске. Работающие процессы и Docker продолжат работу.",
            "Закрытие приложения", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK);
        Model.Error = catalog.LoadDiagnostic ?? Model.Operations.Diagnostic;
        InitializeComponent();
        DataContext = model;
        Model.ResolveDirty = (documents, _) => Task.FromResult(ChooseDirtyAction(documents));
        Model.ConfirmPlaintext = paths => Task.FromResult(MessageBox.Show(OwnedWindows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? this,
            "Значения, включая пароли, будут сохранены открытым текстом:\n\n" + string.Join("\n", paths),
            "Сохранение env-файла", MessageBoxButton.OKCancel, MessageBoxImage.Warning) == MessageBoxResult.OK);
        Model.ReviewPolicy = draft => Dispatcher.InvokeAsync(() => ChoosePolicyAccess(draft)).Task;
        Model.ConfirmImageApplication = message => Dispatcher.InvokeAsync(() => MessageBox.Show(this, message, "Применение образа", MessageBoxButton.OKCancel, MessageBoxImage.Information, MessageBoxResult.Cancel) == MessageBoxResult.OK).Task;
        Closing += ConfirmClose;
        operationTimer.Tick += async (_, _) => await Model.RefreshOperationsAsync(CancellationToken.None);
        Activated += async (_, _) => await Model.RefreshGitBranchAsync();
        Loaded += async (_, _) =>
        {
            var compatibility = await new V8Ci.Gui.Execution.StartupCliCheck().CheckAsync(AppContext.BaseDirectory, CancellationToken.None);
            if (!compatibility.CanRun) Model.Error = string.Join("\n", compatibility.Diagnostics);
            await Model.RefreshOperationsAsync(CancellationToken.None);
            operationTimer.Start();
        };
        Closed += (_, _) => { operationTimer.Stop(); Model.DisposeOperations(); };
    }

    private async void ChooseProject(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFolderDialog { Title = "Локальный репозиторий", Multiselect = false };
        if (Model.SelectedProject is { } current) picker.InitialDirectory = current.RepositoryPath;
        if (picker.ShowDialog(this) != true) return;
        try { await Model.SelectProjectAsync(catalog.Open(picker.FolderName), CancellationToken.None); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Model.Error = "Не удалось открыть проект."; }
    }

    private void ForgetProject(object sender, RoutedEventArgs e)
    {
        if (Model.SelectedProject is not { } project) return;
        var result = MessageBox.Show(this,
            $"Убрать проект из списка недавних?\n\n{project.RepositoryPath}\n\nФайлы проекта не будут удалены.",
            "Убрать проект из списка", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel);
        if (result != MessageBoxResult.OK) return;
        try { catalog.Forget(project); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Model.Error = "Не удалось сохранить список проектов."; }
    }

    private async void RecentProjectChanged(object sender, SelectionChangedEventArgs e)
    {
        if (RecentProjects.SelectedItem is not ProjectIdentity project || Model.SelectedProject?.Id == project.Id) return;
        if (!await Model.SelectProjectAsync(project, CancellationToken.None)) RecentProjects.SelectedItem = Model.SelectedProject;
    }

    private async void ChooseConfiguration(object sender, RoutedEventArgs e)
    {
        if (Model.Documents is not { } documents) return;
        var picker = new OpenFileDialog { Title = "Конфигурация v8-ci", Filter = "YAML (*.yaml;*.yml)|*.yaml;*.yml",
            InitialDirectory = documents.ConfigurationRoot, FileName = Path.GetFileName(documents.ConfigurationPath), CheckFileExists = true };
        if (picker.ShowDialog(this) == true)
            await Model.SelectConfigurationAsync(picker.FileName, CancellationToken.None);
    }

    private DirtySwitchChoice ChooseDirtyAction(DocumentSet documents)
    {
        var choice = DirtySwitchChoice.Cancel;
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Сохранить изменения проекта?", FontSize = 18, Margin = new Thickness(0, 0, 0, 18) });
        var buttons = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(buttons);
        var dialog = new Window { Owner = OwnedWindows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? this, Title = "Несохранённые настройки", Width = 620, SizeToContent = SizeToContent.Height,
            Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner, Background = Background, Foreground = Foreground };
        foreach (var (text, action) in new[] { ("Сохранить", DirtySwitchChoice.Save), ("Отменить", DirtySwitchChoice.Discard), ("Продолжить редактирование", DirtySwitchChoice.Cancel) })
        {
            var button = new Button { Content = text, Margin = new Thickness(0, 0, 10, 0), Padding = new Thickness(12, 8, 12, 8) };
            button.Click += (_, _) => { if (action == DirtySwitchChoice.Save && !ReviewChanges(documents)) return; choice = action; dialog.Close(); };
            buttons.Children.Add(button);
        }
        dialog.ShowDialog();
        return choice;
    }

    private bool ReviewChanges(DocumentSet documents)
    {
        var proposals = documents.Documents.Where(d => d.NeedsDiffApproval).Select(d => (Document: d, Hash: d.DraftHash, Text: d.Draft)).ToArray();
        foreach (var proposal in proposals)
        {
            var grid = new Grid { Margin = new Thickness(16) };
            grid.RowDefinitions.Add(new RowDefinition()); grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition());
            var before = new TextBox { Text = proposal.Document.ReviewText(proposal.Document.OriginalText), IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            var after = new TextBox { Text = proposal.Document.ReviewText(proposal.Text), IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            grid.Children.Add(before); Grid.SetColumn(after, 1); grid.Children.Add(after);
            var confirm = new Button { Content = "Применить замену", Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(12, 8, 12, 8) };
            Grid.SetRow(confirm, 1); Grid.SetColumnSpan(confirm, 2); grid.Children.Add(confirm);
            var dialog = new Window { Owner = this, Title = "Исходный файл → черновик · " + proposal.Document.Path, Width = 900, Height = 600,
                Content = grid, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            confirm.Click += (_, _) => dialog.DialogResult = true;
            if (dialog.ShowDialog() != true) return false;
        }
        if (proposals.Any(p => p.Document.DraftHash != p.Hash)) { Model.Error = "Черновик изменился после просмотра различий."; return false; }
        foreach (var proposal in proposals) documents.ApproveRewrite(proposal.Document.Path, proposal.Hash);
        return true;
    }

    private async void CancelChanges(object sender, RoutedEventArgs e)
    {
        if (!Model.CanReviewSave) return;
        await Model.ReloadDocumentsAsync(CancellationToken.None);
    }

    private void PreviewChanges(object sender, RoutedEventArgs e)
    {
        if (!Model.CanReviewSave || Model.Documents is not { } documents) return;
        var tabs = new TabControl();
        foreach (var document in documents.Documents.Where(d => d.IsDirty))
        {
            var grid = new Grid { Margin = new Thickness(8) };
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition());
            for (var column = 0; column < 2; column++)
            {
                var heading = new TextBlock { Text = column == 0 ? "Было" : "Стало", FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 8) };
                var text = new TextBox { Text = document.ReviewText(column == 0 ? document.OriginalText : document.Draft), IsReadOnly = true,
                    AcceptsReturn = true, FontFamily = new System.Windows.Media.FontFamily("Consolas"), VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                    HorizontalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(0, 0, column == 0 ? 8 : 0, 0) };
                Grid.SetColumn(heading, column); grid.Children.Add(heading);
                Grid.SetColumn(text, column); Grid.SetRow(text, 1); grid.Children.Add(text);
            }
            tabs.Items.Add(new TabItem { Header = Path.GetFileName(document.Path), ToolTip = document.Path, Content = grid });
        }
        if (Model.EnvironmentSettings?.AffectedProfileChanges is { Count: > 0 } impact)
            tabs.Items.Add(new TabItem { Header = "Затронутые профили", Content = new ListBox { ItemsSource = impact } });
        new Window { Owner = this, Title = "Несохранённые изменения · Было → Стало", Width = 1050, Height = 650,
            MinWidth = 650, MinHeight = 400, Content = tabs, Background = Background, Foreground = Foreground,
            WindowStartupLocation = WindowStartupLocation.CenterOwner }.ShowDialog();
    }
    private async void SaveDocuments(object sender, RoutedEventArgs e)
    {
        if (Model.Documents is not { } documents || !ReviewChanges(documents)) return;
        await Model.SaveDocumentsAsync(CancellationToken.None);
    }

    private PolicyReviewChoice ChoosePolicyAccess(PolicyDraft draft)
    {
        var choice = PolicyReviewChoice.Cancel;
        var panel = new StackPanel { Margin = new Thickness(20) };
        panel.Children.Add(new TextBlock { Text = "Доступы для проекта", FontSize = 20, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 0, 0, 12) });
        panel.Children.Add(new TextBlock { Text = Model.RepositoryPath, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        panel.Children.Add(new TextBlock { Text = draft.Path, TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 16) });
        panel.Children.Add(new ItemsControl { ItemsSource = draft.TrustChanges.Count == 0 ? draft.Permissions : draft.TrustChanges });
        var buttons = new WrapPanel { Margin = new Thickness(0, 18, 0, 0) }; panel.Children.Add(buttons);
        var dialog = new Window { Owner = OwnedWindows.OfType<Window>().FirstOrDefault(window => window.IsActive) ?? this,
            Title = "Разрешения CLI", Width = 760, Height = 520, MinWidth = 600, MinHeight = 350,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto },
            Background = Background, Foreground = Foreground, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        foreach (var (label, value) in new[] { ("Сохранить и разрешить", PolicyReviewChoice.Accept), ("Сохранить без доверия", PolicyReviewChoice.SaveUntrusted), ("Отмена", PolicyReviewChoice.Cancel) })
        {
            var button = new Button { Content = label, Margin = new Thickness(0, 0, 10, 8), IsCancel = value == PolicyReviewChoice.Cancel };
            button.Click += (_, _) => { choice = value; dialog.Close(); }; buttons.Children.Add(button);
        }
        dialog.ShowDialog(); return choice;
    }

    private async void ReviewPolicyAccess(object sender, EventArgs e)
    {
        if (Model.Documents is not { } documents || !ReviewChanges(documents)) return;
        await Model.SaveDocumentsAsync(CancellationToken.None);
        if (sender is PolicyView view) await view.RefreshAsync();
    }

    private void OpenEnvironment(object sender, RoutedEventArgs e)
    {
        if (Model.IsBusy || Model.EnvironmentSettings is null || Model.Documents is null) return;
        var editor = new EnvironmentEditor(new(Model.EnvironmentSettings, Model.Documents), async () =>
        {
            if (!ReviewChanges(Model.Documents)) return false;
            return await Model.SaveDocumentsAsync(CancellationToken.None);
        }) { Owner = this };
        editor.ShowDialog();
    }
    private void ProfileEnvironment(object? sender, EventArgs args)
    {
        if (Model.IsBusy || Model.EnvironmentSettings is null || Model.Documents is null) return;
        var editorModel = new EnvironmentEditorViewModel(Model.EnvironmentSettings, Model.Documents)
        { SelectedProfile = (sender as ConfigurationFormView)?.EditingProfile ?? "", PreferredVariable = (sender as ConfigurationFormView)?.RequestedEnvironmentVariable };
        new EnvironmentEditor(editorModel, async () =>
        {
            if (!ReviewChanges(Model.Documents)) return false;
            return await Model.SaveDocumentsAsync(CancellationToken.None);
        }) { Owner = this }.ShowDialog();
    }
    private void OpenRunDocker(object? sender, EventArgs args) => Model.OpenCurrentPcImages();
    private void DetachRecoveredDocker(object sender, RoutedEventArgs args)
    { if (Model.CanDetachRecoveredDocker && Model.SelectedOperationId is { } id) ConfirmDetach(id); }
    private void ProfileDocker(object? sender, EventArgs args) => Model.OpenCurrentPcImages((sender as ConfigurationFormView)?.EditingProfile);
    private void OpenSourceEditor(object sender, RoutedEventArgs args)
    {
        if (Model.Documents is not { } documents) return;
        new SourceEditorWindow(documents, async () =>
        {
            if (!ReviewChanges(documents)) return false;
            return await Model.SaveDocumentsAsync(CancellationToken.None);
        }, document => { Model.SelectedDocument = document; CompareExternal(this, new RoutedEventArgs()); }) { Owner = this, Resources = Resources }.ShowDialog();
    }
    private void DockerEnvironment(object? sender, EventArgs args) => OpenEnvironment(sender ?? this, new RoutedEventArgs());

    private void CopyProjectSettings(object sender, RoutedEventArgs e)
    {
        if (!Model.CanImport) return;
        new ImportSettingsView(new(Model)) { Owner = this }.ShowDialog();
    }

    private async void RestoreDocuments(object sender, RoutedEventArgs e)
    {
        if (MessageBox.Show(this, "Восстановить исходные файлы? Черновики останутся в редакторе.", "Восстановление", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await Model.RestoreDocumentsAsync(CancellationToken.None);
    }

    private async void CompareExternal(object sender, RoutedEventArgs e)
    {
        if (Model.IsBusy || Model.Documents is not { } documents || Model.SelectedDocument is not { } document) return;
        try
        {
            var comparison = await documents.ReadExternalComparisonAsync(document.Path, CancellationToken.None);
            var grid = new Grid { Margin = new Thickness(16) };
            grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition());
            grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            grid.RowDefinitions.Add(new RowDefinition()); grid.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
            var leftLabel = new TextBlock { Text = "Файл на диске", Margin = new Thickness(0, 0, 0, 10) };
            var rightLabel = new TextBlock { Text = "Черновик", Margin = new Thickness(0, 0, 0, 10) };
            grid.Children.Add(leftLabel); grid.Children.Add(rightLabel); Grid.SetColumn(rightLabel, 1);
            var before = new TextBox { Text = comparison.DiskText, IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            var after = new TextBox { Text = comparison.DraftText, IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
            Grid.SetRow(before, 1); Grid.SetRow(after, 1); Grid.SetColumn(after, 1); grid.Children.Add(before); grid.Children.Add(after);
            var confirm = new Button { Content = "Оставить черновик для сохранения", Margin = new Thickness(0, 12, 0, 0), Padding = new Thickness(12, 8, 12, 8) };
            Grid.SetRow(confirm, 2); Grid.SetColumnSpan(confirm, 2); grid.Children.Add(confirm);
            var dialog = new Window { Owner = this, Title = "Сравнение · " + document.Path, Width = 900, Height = 600,
                Content = grid, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            confirm.Click += (_, _) => dialog.DialogResult = true;
            if (dialog.ShowDialog() != true) return;
            if (!await documents.AcceptExternalBaseAsync(comparison, CancellationToken.None))
                Model.Error = "Файл или черновик изменился. Откройте сравнение повторно.";
            else Model.Error = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        { Model.Error = "Не удалось прочитать файл для сравнения."; }
    }

    private async void AcceptCurrentFiles(object sender, RoutedEventArgs e)
    {
        if (Model.IsBusy || Model.Documents is not { HasUnresolvedWrites: true } documents) return;
        try
        {
            var review = await Model.SaveCoordinator.ReviewRecoveryAsync(documents, CancellationToken.None);
            var panel = new DockPanel { Margin = new Thickness(16) };
            var confirm = new Button { Content = "Принять текущие файлы", Padding = new Thickness(12, 8, 12, 8), Margin = new Thickness(0, 12, 0, 0) };
            DockPanel.SetDock(confirm, Dock.Bottom); panel.Children.Add(confirm);
            var message = new TextBlock { Text = review.OriginalBackupUnavailable ? "Исходные файлы восстановить нельзя. Текущие файлы станут основой; черновики останутся." : "Текущие файлы станут основой; черновики останутся.", TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) };
            DockPanel.SetDock(message, Dock.Top); panel.Children.Add(message);
            var tabs = new TabControl(); panel.Children.Add(tabs);
            foreach (var file in review.Files)
            {
                var grid = new Grid(); grid.ColumnDefinitions.Add(new ColumnDefinition()); grid.ColumnDefinitions.Add(new ColumnDefinition());
                var disk = new TextBox { Text = file.DiskText, IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
                var draft = new TextBox { Text = file.DraftText, IsReadOnly = true, AcceptsReturn = true, VerticalScrollBarVisibility = ScrollBarVisibility.Auto, HorizontalScrollBarVisibility = ScrollBarVisibility.Auto };
                grid.Children.Add(disk); grid.Children.Add(draft); Grid.SetColumn(draft, 1);
                tabs.Items.Add(new TabItem { Header = Path.GetFileName(file.Path), ToolTip = file.Path, Content = grid });
            }
            var dialog = new Window { Owner = this, Title = "Файлы на диске → сохранённая основа · справа черновики", Width = 950, Height = 650, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
            confirm.Click += (_, _) => dialog.DialogResult = true;
            if (dialog.ShowDialog() != true) return;
            var result = await Model.SaveCoordinator.AcceptCurrentAsync(documents, review, Model.GetLockedPaths(), CancellationToken.None);
            Model.Error = result.Success ? null : string.Join("\n", result.Diagnostics);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Text.DecoderFallbackException)
        { Model.Error = "Не удалось прочитать текущее состояние файлов."; }
    }

    private async void ReloadDocuments(object sender, RoutedEventArgs e)
    {
        if (Model.Documents?.IsDirty == true && MessageBox.Show(this, "Отменить несохранённые изменения и перечитать файлы?", "Перезагрузка настроек", MessageBoxButton.OKCancel) != MessageBoxResult.OK) return;
        await Model.ReloadDocumentsAsync(CancellationToken.None);
    }

    private async void ConfirmClose(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (closeConfirmed) return;
        if (closeWaiting) { e.Cancel = true; return; }
        if (Model.IsBusy) { e.Cancel = true; return; }
        if (Model.HasOwnedOperations)
        {
            e.Cancel = true;
            if (MessageBox.Show(this, "Отменить активные операции и закрыть приложение после завершения CLI и очистки?", "Закрытие приложения", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
            closeWaiting = true;
            try
            {
                await Model.CancelOwnedAndWaitAsync();
                if (Model.HasOwnedOperations) { Model.Error = "Дождитесь завершения управляемых операций перед закрытием."; return; }
                _ = Dispatcher.BeginInvoke(new Action(Close));
            }
            catch (IOException error) { Model.Error = error.Message; }
            finally { closeWaiting = false; }
            return;
        }
        if (Model.Operations.Active.Count != 0 && !confirmCloseWithRecordedOperations())
        { e.Cancel = true; return; }
        if (Model.Documents is not { IsDirty: true } documents) return;
        e.Cancel = true;
        var choice = ChooseDirtyAction(documents);
        if (choice == DirtySwitchChoice.Cancel) return;
        if (choice == DirtySwitchChoice.Save)
        {
            if (!await Model.SaveDocumentsAsync(CancellationToken.None) || documents.IsDirty) return;
        }
        else if (documents.HasUnresolvedWrites && !await Model.RestoreDocumentsAsync(CancellationToken.None)) return;
        closeConfirmed = true;
        _ = Dispatcher.BeginInvoke(new Action(Close));
    }

    private void OpenRepository(object sender, RoutedEventArgs e)
    {
        try { Process.Start(new ProcessStartInfo("https://github.com/Kyrales/v8-ci") { UseShellExecute = true }); }
        catch (System.ComponentModel.Win32Exception) { Model.Error = "Не удалось открыть браузер."; }
    }

    private async void SelectBuild(object sender, RoutedEventArgs e)
    {
        if ((sender as FrameworkElement)?.DataContext is BuildCardViewModel build)
            await Model.SelectBuildAsync(build, CancellationToken.None);
    }

    private void ShowAllBuilds(object sender, RoutedEventArgs e)
    {
        if (Model.ActiveBuildCount == 0) return;
        var list = new ListBox { ItemsSource = Model.ActiveBuilds, DisplayMemberPath = nameof(BuildCardViewModel.FullDescription), Margin = new Thickness(16) };
        var panel = new DockPanel();
        var copy = new Button { Content = "Копировать ID сборки", IsEnabled = false, Margin = new Thickness(16, 0, 16, 8), HorizontalAlignment = HorizontalAlignment.Left };
        DockPanel.SetDock(copy, Dock.Bottom); panel.Children.Add(copy);
        copy.SetBinding(IsEnabledProperty, new System.Windows.Data.Binding("SelectedItem.CanCopyRunId") { Source = list, FallbackValue = false, TargetNullValue = false });
        copy.SetBinding(ContentProperty, new System.Windows.Data.Binding("SelectedItem.CopyIdCaption") { Source = list, FallbackValue = "Копировать ID", TargetNullValue = "Копировать ID" });
        copy.Click += (_, _) => { if (list.SelectedItem is BuildCardViewModel build) CopyBuildIdToClipboard(build); };
        var detach = new Button { Content = "Отвязать неизвестную операцию…", IsEnabled = false, Margin = new Thickness(16, 0, 16, 16), HorizontalAlignment = HorizontalAlignment.Left };
        DockPanel.SetDock(detach, Dock.Bottom); panel.Children.Add(detach); panel.Children.Add(list);
        list.SelectionChanged += (_, _) => detach.IsEnabled = list.SelectedItem is BuildCardViewModel selected && Model.Operations.Active.Any(record => record.Id == selected.OperationId && record.State == V8Ci.Gui.Execution.OperationState.Unknown);
        detach.Click += (_, _) => { if (list.SelectedItem is BuildCardViewModel selected) ConfirmDetach(selected.OperationId); };
        var dialog = new Window { Owner = this, Title = "Сборки проектов", Width = 720, Height = 420, Content = panel, WindowStartupLocation = WindowStartupLocation.CenterOwner };
        async void Select()
        {
            if (list.SelectedItem is not BuildCardViewModel build) return;
            await Model.SelectBuildAsync(build, CancellationToken.None);
            dialog.Close();
        }
        list.MouseDoubleClick += (_, _) => Select();
        list.KeyDown += (_, e) => { if (e.Key == Key.Enter) Select(); };
        dialog.ShowDialog();
    }
    private void DetachRecovered(object sender, EventArgs args)
    { if (Model.Run?.RecoveredOperationId is { } id) ConfirmDetach(id); }
    private void PrepareAdditionalRun(object sender, EventArgs args) => Model.PrepareAdditionalRun();
    private void CopyBuildId(object sender, RoutedEventArgs e)
    { e.Handled = true; if ((sender as FrameworkElement)?.DataContext is BuildCardViewModel build) CopyBuildIdToClipboard(build); }
    private void CopyBuildIdToClipboard(BuildCardViewModel build)
    {
        if (!build.CanCopyRunId) return;
        try { Clipboard.SetText(build.RunIdText); }
        catch (System.Runtime.InteropServices.ExternalException) { Model.Error = "Буфер обмена занят. Повторите копирование."; }
    }
    private async void ConfirmDetach(Guid id)
    {
        var checkpoint = Model.Operations.Active.FirstOrDefault(record => record.Id == id)?.ComponentBuild;
        var message = checkpoint is null ? "После проверки процессов отвязать эту операцию? GUI снимет свои блокировки. CLI продолжит работу, базы и контейнеры останутся, состояние сборки не изменится." :
            $"Убедитесь, что процесс подготовки и сборка в Docker завершились. Отвязать операцию {id}?\n\nИтоговый тег: {checkpoint.TargetReference}\nПрежний ID: {checkpoint.OldTargetId ?? "образ отсутствовал"}\nID кандидата: {checkpoint.CandidateId ?? "не подтверждён"}\nВременные теги: {string.Join(", ", checkpoint.ComponentAliases.Append(checkpoint.CandidateReference))}\nКаталог: {checkpoint.WorkspaceDirectory}\n\nGUI не остановит Docker. Перед снятием блокировки он сверит итоговый тег и при необходимости предложит восстановить прежний образ. Временные теги остаются для проверки в Docker Desktop; копии файлов можно удалить в разделе Docker.";
        if (MessageBox.Show(this, message, "Отвязать операцию", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        try
        {
            if (checkpoint is not null)
            {
                using var deadline = new CancellationTokenSource(TimeSpan.FromMinutes(2));
                if (!await new V8Ci.Gui.Docker.ComponentBuildRecovery(Model.Operations).RestorePreviousTargetAsync(id, value =>
                    Task.FromResult(MessageBox.Show(this,
                        $"Итоговый тег {value.TargetReference} указывает на кандидата незавершённой сборки.\nВосстановить прежний ID {value.OldTargetId ?? "(тег отсутствовал — удалить тег кандидата)"} перед снятием блокировки?",
                        "Восстановить прежний образ", MessageBoxButton.OKCancel, MessageBoxImage.Question, MessageBoxResult.Cancel) == MessageBoxResult.OK), deadline.Token)) return;
            }
            Model.DetachUnknown(id);
        }
        catch (OperationCanceledException) { Model.Error = "Проверка восстановления не завершена. Блокировка сохранена."; }
        catch (Exception error) when (error is IOException or InvalidOperationException or System.Text.Json.JsonException or UnauthorizedAccessException)
        { Model.Error = "Не удалось отвязать операцию: " + error.Message; }
    }
}
