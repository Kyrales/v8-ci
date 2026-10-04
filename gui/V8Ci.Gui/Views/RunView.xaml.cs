using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Windows.Threading;

namespace V8Ci.Gui.Views;

public partial class RunView : UserControl
{
    private readonly DispatcherTimer freshness = new() { Interval = TimeSpan.FromSeconds(5) };
    private CancellationTokenSource? refreshLifetime;
    public RunView()
    {
        InitializeComponent();
        Loaded += (_, _) => { refreshLifetime ??= new(); freshness.Start(); };
        Unloaded += (_, _) => { freshness.Stop(); refreshLifetime?.Cancel(); refreshLifetime?.Dispose(); refreshLifetime = null; };
        freshness.Tick += async (_, _) => await RefreshReadinessAsync();
        IsVisibleChanged += async (_, _) => { if (IsVisible && IsLoaded) await RefreshReadinessAsync(); };
    }
    private async Task RefreshReadinessAsync()
    {
        if (!IsVisible || Model is not { CanRun: true } model || refreshLifetime is not { } lifetime) return;
        try { await model.RefreshReadinessAsync(lifetime.Token); }
        catch (OperationCanceledException) { }
    }
    private RunViewModel? Model => DataContext as RunViewModel;
    private async void Check(object sender, RoutedEventArgs e) { if (Model is { } model) await model.CheckAsync(CancellationToken.None); }
    private async void ShowPlan(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ShowPlanAsync(CancellationToken.None); }
    private async void Start(object sender, RoutedEventArgs e) { if (Model is { } model) await model.StartAsync(CancellationToken.None); }
    private async void ConfigureStaged(object sender, RoutedEventArgs e)
    {
        if (Model is not { PolicySettings: { IsExternal: false } policy } model) return;
        var editor = new PolicyView { Workspace = policy };
        try
        {
            await editor.EditOptionsAsync(true, await model.DiscoverStagedToolsAsync(), Window.GetWindow(this));
            model.ApplyStagedPaths();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
        { MessageBox.Show(Window.GetWindow(this), "Не удалось прочитать настройки staged CI. Проверьте окружение и пути к инструментам.", "Staged CI", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private async void Cancel(object sender, RoutedEventArgs e)
    {
        if (Model is not { } model) return;
        try { await model.CancelAsync(); }
        catch (IOException) { MessageBox.Show(Window.GetWindow(this), "CLI не принял отмену. Проверьте журнал и состояние запуска.", "Отмена CLI", MessageBoxButton.OK, MessageBoxImage.Information); }
    }
    private void ChooseCli(object sender, RoutedEventArgs e)
    {
        var picker = new OpenFileDialog { Title = "v8-ci CLI", Filter = "v8-ci.exe|v8-ci.exe|Приложения|*.exe", CheckFileExists = true };
        if (picker.ShowDialog(Window.GetWindow(this)) == true && Model is { } model) model.ExecutablePath = picker.FileName;
    }
}
