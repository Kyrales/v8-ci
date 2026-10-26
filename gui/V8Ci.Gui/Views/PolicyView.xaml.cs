using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Views;

public partial class PolicyView : UserControl
{
    public static readonly DependencyProperty WorkspaceProperty = DependencyProperty.Register(nameof(Workspace), typeof(PolicyWorkspace), typeof(PolicyView),
        new PropertyMetadata(null, (sender, args) => ((PolicyView)sender).WorkspaceChanged((PolicyWorkspace?)args.OldValue)));
    public PolicyWorkspace? Workspace { get => (PolicyWorkspace?)GetValue(WorkspaceProperty); set => SetValue(WorkspaceProperty, value); }
    public event EventHandler? ReviewRequested;
    private bool busy;
    private bool updateQueued;
    private PolicyWorkspace? subscribedWorkspace;
    public PolicyView()
    {
        InitializeComponent(); Loaded += async (_, _) => { Subscribe(); await RefreshAsync(); };
        Unloaded += (_, _) => Unsubscribe();
        IsVisibleChanged += async (_, _) => { if (IsVisible && IsLoaded) await RefreshAsync(); };
    }
    private void Subscribe()
    {
        if (Workspace == subscribedWorkspace) return;
        Unsubscribe(); subscribedWorkspace = Workspace;
        if (subscribedWorkspace is { } workspace) { workspace.Updated += WorkspaceUpdated; workspace.InputsChanged += InputsChanged; }
    }
    private void Unsubscribe()
    {
        if (subscribedWorkspace is { } workspace) { workspace.Updated -= WorkspaceUpdated; workspace.InputsChanged -= InputsChanged; }
        subscribedWorkspace = null;
    }
    private async void WorkspaceChanged(PolicyWorkspace? previous) { Subscribe(); if (IsLoaded) await RefreshAsync(); }
    private void WorkspaceUpdated(object? sender, EventArgs e)
    {
        if (Dispatcher.CheckAccess()) { if (sender is PolicyWorkspace workspace && Workspace == workspace) Render(workspace); }
        else _ = Dispatcher.BeginInvoke(new Action(() => { if (sender is PolicyWorkspace workspace && Workspace == workspace) Render(workspace); }));
    }
    private void InputsChanged(object? sender, EventArgs e)
    {
        if (!Dispatcher.CheckAccess()) { _ = Dispatcher.BeginInvoke(new Action(() => InputsChanged(sender, e))); return; }
        if (updateQueued || !IsLoaded || !IsVisible) return;
        updateQueued = true;
        _ = Dispatcher.BeginInvoke(new Action(async () => { updateQueued = false; if (IsLoaded && IsVisible) await RefreshAsync(); }));
    }
    public async Task RefreshAsync()
    {
        if (Workspace is not { } workspace) return;
        await workspace.RefreshAsync(CancellationToken.None);
        if (Dispatcher.HasShutdownStarted) return;
        if (Dispatcher.CheckAccess()) { if (Workspace == workspace) Render(workspace); }
        else await Dispatcher.InvokeAsync(() => { if (Workspace == workspace) Render(workspace); });
    }
    private void Render(PolicyWorkspace workspace)
    {
        PolicyPath.Text = workspace.EffectivePath;
        Status.Text = (workspace.IsExternal ? "Внешняя политика" : "Настроено автоматически") + (workspace.IsTrusted ? " · Доступы подтверждены" : " · Требуется проверка доступов");
        Options.IsEnabled = !workspace.IsExternal;
        var permissions = workspace.Preview?.Permissions ?? [];
        EnvironmentPermissions.ItemsSource = permissions.Where(value => value.StartsWith("Переменная: ", StringComparison.Ordinal)).Select(value => value[12..]);
        MountPermissions.ItemsSource = permissions.Where(value => value.StartsWith("Монтирование: ", StringComparison.Ordinal)).Select(value => value[14..]);
        LockPermissions.ItemsSource = permissions.Where(value => value.StartsWith("Общая блокировка: ", StringComparison.Ordinal)).Select(value => value[18..]);
        Permissions.ItemsSource = permissions.Where(value => !value.StartsWith("Переменная: ", StringComparison.Ordinal) && !value.StartsWith("Монтирование: ", StringComparison.Ordinal) && !value.StartsWith("Общая блокировка: ", StringComparison.Ordinal));
        Sources.ItemsSource = workspace.Preview?.Sources;
        Error.Text = workspace.Diagnostic;
    }
    private async void UseGenerated(object sender, RoutedEventArgs e)
    { await ChangeAsync(workspace => workspace.UseGeneratedAsync(CancellationToken.None)); }
    private async void ChooseExternal(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Filter = "Политика YAML|*.yaml;*.yml|Все файлы|*.*", CheckFileExists = true };
        if (picker.ShowDialog(Window.GetWindow(this)) == true)
            await ChangeAsync(workspace => workspace.SelectExternalAsync(picker.FileName, CancellationToken.None));
    }
    private async Task ChangeAsync(Func<PolicyWorkspace, Task> action)
    {
        if (busy || Workspace is not { } workspace) return;
        busy = true; Root.IsEnabled = false;
        try { await action(workspace); await RefreshAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { Error.Text = error.Message; }
        finally { busy = false; Root.IsEnabled = true; }
    }
    private void ReviewAccess(object sender, RoutedEventArgs e)
    { Workspace?.RequestReview(); ReviewRequested?.Invoke(this, EventArgs.Empty); }

    private async void PrepareEnvironment(object sender, RoutedEventArgs e)
    {
        if (busy || Workspace is not { } workspace) return;
        busy = true; Root.IsEnabled = false;
        try { Error.Text = workspace.PrepareLocalAllureLockRoot(); await RefreshAsync(); }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException)
        { Error.Text = error.Message; }
        finally { busy = false; Root.IsEnabled = true; }
    }

    private async void EditOptions(object sender, RoutedEventArgs e)
        => await EditOptionsAsync();

    public async Task EditOptionsAsync(bool enableStaged = false, IReadOnlyList<string>? proposedTools = null, Window? owner = null)
    {
        if (Workspace is not { IsExternal: false } workspace) return;
        owner ??= Window.GetWindow(this);
        if (owner is null) throw new InvalidOperationException("Не найдено окно редактора политики.");
        var settings = workspace.Settings;
        if (enableStaged) settings = settings with { Staged = true, Continuation = StagedPolicyDefaults.Create(workspace.Project, settings.Continuation, tools: proposedTools) };
        var panel = new StackPanel { Margin = new Thickness(18) };
        TextBox Field(string label, string value, string? tooltip = null, bool multiline = false)
        {
            panel.Children.Add(new TextBlock { Text = label, Margin = new Thickness(0, 10, 0, 5) });
            var box = new TextBox { Text = value, ToolTip = tooltip, AcceptsReturn = multiline,
                MinHeight = multiline ? 65 : 0, VerticalScrollBarVisibility = multiline ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled };
            System.Windows.Automation.AutomationProperties.SetName(box, label); panel.Children.Add(box); return box;
        }
        var names = Field("Дополнительные переменные", string.Join("\n", settings.Manual.AllowedEnv), "По одному имени на строке. Значения здесь не хранятся.", true);
        var mounts = Field("Дополнительные папки монтирования", string.Join("\n", settings.Manual.MountRoots), "Абсолютные пути, по одному на строке.", true);
        var locks = Field("Дополнительные общие блокировки", string.Join("\n", settings.Manual.SharedLockRoots), "Абсолютные пути, по одному на строке.", true);
        var staged = new CheckBox { Content = "Разрешить продолжение CI", IsChecked = settings.Staged, Margin = new Thickness(0, 18, 0, 8) }; panel.Children.Add(staged);
        var continuationPanel = new StackPanel(); panel.Children.Add(continuationPanel);
        // The continuation fields use the same field factory and are moved into a collapsible group below.
        var start = panel.Children.Count;
        var states = Field("Корни состояния", string.Join("\n", settings.Continuation.ManagedStateRoots.Select(pair => pair.Key + "=" + pair.Value)), "ID=абсолютный путь, по одному на строке.", true);
        var export = Field("Папки передачи CI", string.Join("\n", settings.Continuation.CiExportRoots), "По одному абсолютному пути на строке.", true);
        var durable = Field("Папка блокировок продолжения", settings.Continuation.DurableLockRoot);
        var instance = Field("ID экземпляра runner", settings.Continuation.RunnerInstanceId);
        var lease = Field("Аренда процесса", settings.Continuation.ProcessLease, "Например: 10m, 30s, 1h.");
        var tools = Field("Инструменты", string.Join("\n", settings.Continuation.ToolPaths), "Абсолютные пути к exe. CLI проверит права доступа перед запуском.", true);
        var maxBytes = Field("Максимальный объём передачи, байт", settings.Continuation.MaxHandoffBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var maxFiles = Field("Максимальное число файлов", settings.Continuation.MaxHandoffFiles.ToString(System.Globalization.CultureInfo.InvariantCulture));
        var maxFileBytes = Field("Максимальный размер файла, байт", settings.Continuation.MaxHandoffFileBytes.ToString(System.Globalization.CultureInfo.InvariantCulture));
        while (panel.Children.Count > start) { var element = panel.Children[start]; panel.Children.RemoveAt(start); continuationPanel.Children.Add(element); }
        void Toggle() => continuationPanel.Visibility = staged.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
        staged.Checked += (_, _) => Toggle(); staged.Unchecked += (_, _) => Toggle(); Toggle();
        var diagnostic = new TextBlock { TextWrapping = TextWrapping.Wrap, Foreground = (System.Windows.Media.Brush)owner.FindResource("ErrorBrush"), Margin = new Thickness(0, 12, 0, 0) }; panel.Children.Add(diagnostic);
        var apply = new Button { Content = "Применить к черновику", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 16, 0, 0) }; panel.Children.Add(apply);
        var dialog = new Window { Owner = owner, Title = enableStaged ? "Доступы staged CI" : "Дополнительные разрешения", Width = 700, Height = 650, MinWidth = 600, MinHeight = 400,
            Content = new ScrollViewer { Content = panel, VerticalScrollBarVisibility = ScrollBarVisibility.Auto }, Background = (System.Windows.Media.Brush)owner.FindResource("BackgroundBrush"),
            Foreground = (System.Windows.Media.Brush)owner.FindResource("TextBrush"), WindowStartupLocation = WindowStartupLocation.CenterOwner };
        static string[] Lines(string text) => text.Split('\n').Select(line => line.Trim()).Where(line => line.Length > 0).ToArray();
        apply.Click += (_, _) =>
        {
            try
            {
                var stateRoots = Lines(states.Text).Select(line => line.Split('=', 2)).ToDictionary(parts => parts[0], parts => parts.Length == 2 ? parts[1] : throw new ArgumentException("Ожидается ID=путь."), StringComparer.Ordinal);
                var proposed = settings with { Manual = settings.Manual with { AllowedEnv = Lines(names.Text), MountRoots = Lines(mounts.Text), SharedLockRoots = Lines(locks.Text) },
                    Staged = staged.IsChecked == true, Continuation = new() { ManagedStateRoots = stateRoots, CiExportRoots = Lines(export.Text), DurableLockRoot = durable.Text,
                        RunnerInstanceId = instance.Text, ProcessLease = lease.Text, ToolPaths = Lines(tools.Text), MaxHandoffBytes = ulong.Parse(maxBytes.Text, System.Globalization.CultureInfo.InvariantCulture),
                        MaxHandoffFiles = uint.Parse(maxFiles.Text, System.Globalization.CultureInfo.InvariantCulture), MaxHandoffFileBytes = ulong.Parse(maxFileBytes.Text, System.Globalization.CultureInfo.InvariantCulture) } };
                if (proposed.Manual.AllowedEnv.Any(name => !EnvDocument.ValidName(name))) throw new ArgumentException("Проверьте имена дополнительных переменных.");
                foreach (var path in proposed.Manual.MountRoots.Concat(proposed.Manual.SharedLockRoots))
                    if (!Path.IsPathFullyQualified(path) || !Directory.Exists(path)) throw new ArgumentException("Выберите существующий абсолютный каталог разрешения.");
                if (enableStaged && proposed.Staged) StagedPolicyDefaults.PrepareDirectories(proposed.Continuation);
                workspace.SetSettings(proposed);
                dialog.DialogResult = true;
            }
            catch (Exception error) when (error is ArgumentException or FormatException or OverflowException or InvalidOperationException or IOException or UnauthorizedAccessException) { diagnostic.Text = error is IOException or UnauthorizedAccessException ? "Не удалось создать каталоги staged CI." : error.Message; }
        };
        if (dialog.ShowDialog() == true) await workspace.RefreshAsync(CancellationToken.None);
    }
}
