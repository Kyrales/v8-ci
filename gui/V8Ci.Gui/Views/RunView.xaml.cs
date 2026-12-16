using System.IO;
using System.Windows;
using System.Windows.Controls;
using Microsoft.Win32;
using System.Windows.Threading;
using System.ComponentModel;
using System.Diagnostics;
using System.Windows.Input;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public partial class RunView : UserControl
{
    internal void SetRunGraphVisible(bool visible) =>
        RunGraphHost.Visibility = visible ? Visibility.Visible : Visibility.Collapsed;

    private bool replacingRunImages,loadingRunImages;
    private CancellationTokenSource imageChoiceLifetime=new();
    private void CancelImageChoices()
    {
        imageChoiceLifetime.Cancel();imageChoiceLifetime.Dispose();imageChoiceLifetime=new();
        replacingRunImages=true;
        try{RunImagePicker.ItemsSource=null;}finally{replacingRunImages=false;}
    }
    private async void LoadRunImages(object? sender,EventArgs args)
    {
        if(loadingRunImages||Model is not {} model)return;
        loadingRunImages=true;var ct=imageChoiceLifetime.Token;
        try
        {
            var images=await model.ReadImageChoicesAsync(ct);
            if(ct.IsCancellationRequested||Model!=model||!model.InputsEditable)return;
            replacingRunImages=true;
            try{RunImagePicker.ItemsSource=images;RunImagePicker.SelectedItem=images.FirstOrDefault(model.IsCurrentRunImage);}
            finally{replacingRunImages=false;}
        }
        catch(OperationCanceledException){}
        catch(Exception error) when(error is IOException or InvalidOperationException or System.Text.Json.JsonException or TimeoutException){ShowLogError(error.Message);}
        finally{loadingRunImages=false;}
    }
    private async void SelectRunImage(object sender,SelectionChangedEventArgs args)
    {
        if(replacingRunImages||loadingRunImages||RunImagePicker.SelectedItem is not Servers.ServerImage image||Model is not {} model)return;
        var ct=imageChoiceLifetime.Token;
        try{await model.SelectRunImageAsync(image,ct);}
        catch(OperationCanceledException){}
        catch(Exception error) when(error is IOException or InvalidOperationException or System.Text.Json.JsonException or TimeoutException){ShowLogError(error.Message);}
        finally
        {
            if(!ct.IsCancellationRequested&&Model==model)
            {
            replacingRunImages=true;
            try{RunImagePicker.SelectedItem=(RunImagePicker.ItemsSource as IEnumerable<Servers.ServerImage>)?.FirstOrDefault(model.IsCurrentRunImage);}
            finally{replacingRunImages=false;}
            }
        }
    }
    public event EventHandler? DockerRequested;
    private void OpenDocker(object sender, RoutedEventArgs args) => DockerRequested?.Invoke(this, EventArgs.Empty);
    public event EventHandler? DetachRequested;
    public event EventHandler? HistoryBackRequested;
    public event EventHandler? HistoryRepeatRequested;
    public event EventHandler? PolicyReviewRequested;
    public event EventHandler? NewRunRequested;
    private void NewRun(object sender, RoutedEventArgs args) => NewRunRequested?.Invoke(this, EventArgs.Empty);
    private void ReviewPolicy(object sender, RoutedEventArgs args) => PolicyReviewRequested?.Invoke(this, EventArgs.Empty);
    private void BackToHistory(object sender, RoutedEventArgs args) => HistoryBackRequested?.Invoke(this, EventArgs.Empty);
    private void RepeatHistory(object sender, RoutedEventArgs args) => HistoryRepeatRequested?.Invoke(this, EventArgs.Empty);
    private void OpenSonar(object sender, RoutedEventArgs args)
    {
        if (Model?.SonarReport is not { } report || new ResultLinks().ResolveAllure(report.AbsoluteUri) is null) return;
        try { Process.Start(new ProcessStartInfo(report.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { ShowLogError("Не удалось открыть браузер."); }
    }
    private void OpenAllure(object sender, RoutedEventArgs args)
    {
        if (Model?.AllureReport is not { } report || new ResultLinks().ResolveAllure(report.AbsoluteUri) is null) return;
        try { Process.Start(new ProcessStartInfo(report.AbsoluteUri) { UseShellExecute = true }); }
        catch (Win32Exception) { ShowLogError("Не удалось открыть браузер."); }
    }
    private async void OpenTestDetail(object? sender, RunTestDetailEventArgs args)
    {
        if (Model is not { } model) return;
        try
        {
            var details = await model.ReadStageDetailAsync(args.Id, args.Category, refreshLifetime?.Token ?? CancellationToken.None);
            if (Model != model) return;
            var title = args.Category switch { "failed" => "Упавшие тесты", "infrastructure" => "Ошибка инфраструктуры", _ => "Ошибки" };
            var content = new TextBox
            {
                Text = details.Count == 0 ? "Подробности для этой попытки пока недоступны." : string.Join("\n\n", details),
                TextWrapping = TextWrapping.Wrap, IsReadOnly = true, AcceptsReturn = true,
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto, Margin = new Thickness(12),
            };
            var dialog = new Window
            {
                Owner = Window.GetWindow(this), Title = title, Content = content, Width = 620, Height = 360,
                WindowStartupLocation = WindowStartupLocation.CenterOwner,
            };
            dialog.ShowDialog();
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or TimeoutException or Renci.SshNet.Common.SshException)
        { ShowLogError("Не удалось прочитать результаты этапа."); }
    }

    private async void OpenArtifactFolder(object sender, RoutedEventArgs args)
    {
        if (sender is not FrameworkElement { DataContext: ResultArtifact artifact } || Model is not { } model) return;
        try
        {
            var folder = await model.GetArtifactFolderAsync(artifact,refreshLifetime?.Token ?? CancellationToken.None);
            if (folder is null) { ShowLogError("Артефакт не найден или его путь изменился."); return; }
            var start = new ProcessStartInfo(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows), "explorer.exe")) { UseShellExecute = false };
            start.ArgumentList.Add(folder); Process.Start(start);
        }
        catch (Exception error) when (error is Win32Exception or IOException or UnauthorizedAccessException or TimeoutException or Renci.SshNet.Common.SshException) { ShowLogError("Не удалось открыть папку артефакта."); }
        catch (OperationCanceledException) { }
    }
    private void DetachRecovered(object sender, RoutedEventArgs args) => DetachRequested?.Invoke(this, EventArgs.Empty);
    private readonly DispatcherTimer freshness = new() { Interval = TimeSpan.FromSeconds(1) };
    private CancellationTokenSource? refreshLifetime;
    private RunViewModel? subscribedModel;
    private RunLogViewModel? subscribedLog;
    private DateTime nextReadinessCheck;
    private bool cliScrollQueued;
    private string? detailsRunId;
    public RunView()
    {
        InitializeComponent();
        StageGraphView.FillAbove(RunLogs);
        IsVisibleChanged += (_, _) => { if (IsVisible) StageGraphView.CollapseGroups(); };
        Unloaded+=(_,_)=>CancelImageChoices();
        DataContextChanged+=(_,_)=>CancelImageChoices();
        IsVisibleChanged+=(_,_)=>{if(!IsVisible)CancelImageChoices();};
        StageLogList.RequestBringIntoView+=KeepLogScrollInside;
        CliLog.RequestBringIntoView+=KeepLogScrollInside;
        Loaded += (_, _) => { refreshLifetime ??= new(); AttachLog(); freshness.Start(); };
        Unloaded += (_, _) => { freshness.Stop(); DetachLog(); refreshLifetime?.Cancel(); refreshLifetime?.Dispose(); refreshLifetime = null; };
        DataContextChanged += (_, _) => { if (IsLoaded) AttachLog(); };
        freshness.Tick += async (_, _) => await RefreshReadinessAsync();
        IsVisibleChanged += async (_, _) => { if (IsVisible && IsLoaded) await RefreshReadinessAsync(); };
    }
    private async Task RefreshReadinessAsync()
    {
        if (!IsVisible || Model is not { } model || model.IsRemoteMode || refreshLifetime is not { } lifetime) return;
        try
        {
            if (model.CanRun && DateTime.UtcNow >= nextReadinessCheck)
            { nextReadinessCheck = DateTime.UtcNow.AddSeconds(5); await model.RefreshReadinessAsync(lifetime.Token); }
            if (model.CurrentRun is not null)
            {
                if (!model.IsActive) await model.RefreshRunAsync(lifetime.Token);
                await model.RunLog.ReadNextPageAsync(lifetime.Token);
            }
        }
        catch (OperationCanceledException) { }
    }
    private void AttachLog()
    {
        DetachLog(); subscribedModel = Model; subscribedLog = Model?.RunLog;
        if (subscribedModel is not null) { subscribedModel.PropertyChanged += ModelChanged; subscribedModel.Log.CollectionChanged += CliRowsChanged; }
        if (subscribedLog is not null) { subscribedLog.RowsChanged += ScrollLogToLatest; subscribedLog.PropertyChanged += StageLogChanged; }
    }
    private void DetachLog()
    {
        if (subscribedModel is not null) { subscribedModel.PropertyChanged -= ModelChanged; subscribedModel.Log.CollectionChanged -= CliRowsChanged; }
        if (subscribedLog is not null) { subscribedLog.RowsChanged -= ScrollLogToLatest; subscribedLog.PropertyChanged -= StageLogChanged; }
        subscribedModel = null; subscribedLog = null;
    }
    private async void ModelChanged(object? sender, PropertyChangedEventArgs args)
    {
        if(args.PropertyName==nameof(RunViewModel.RepositoryPath))CancelImageChoices();
        if(args.PropertyName==nameof(RunViewModel.RunImageReference))CancelImageChoices();
        if (args.PropertyName == nameof(RunViewModel.RunLog)) AttachLog();
        if (args.PropertyName == nameof(RunViewModel.IsPartialPipeline) && Model is { IsPartialPipeline: true, StageSelection: null, CanPrepare: true } model)
        {
            try { await model.ShowPlanAsync(refreshLifetime?.Token ?? CancellationToken.None, true); }
            catch (OperationCanceledException) { }
        }
    }
    private void ScrollLogToLatest()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (IsLoaded && Model?.RunLog.AutoScroll == true && StageLogList.Items.Count != 0)
                StageLogList.ScrollIntoView(StageLogList.Items[^1]);
        }, DispatcherPriority.Background);
    }
    private void KeepLogScrollInside(object sender,RequestBringIntoViewEventArgs args)=>args.Handled=true;
    private void StageSelected(object? sender, PipelineStageSelectedEventArgs args)
    { if (Model is { } model) model.RunLog.SelectedStageId = args.StageId; }
    private async void StageLogChanged(object? sender,PropertyChangedEventArgs args)
    {
        if(args.PropertyName!=nameof(RunLogViewModel.SelectedStageId) || Model?.RemoteRefreshRequested is not { } refresh) return;
        try { await refresh(); }
        catch(OperationCanceledException) { }
        catch(Exception error) when(error is IOException or TimeoutException or Renci.SshNet.Common.SshException) { ShowLogError(error.Message); }
    }
    private void LogWheel(object sender, MouseWheelEventArgs args) { if (args.Delta > 0) Model?.RunLog.UserScrolledUp(); }
    private void CliWheel(object sender,MouseWheelEventArgs args) { if(args.Delta>0) CliFollow.IsChecked=false; }
    private void CliKey(object sender,KeyEventArgs args) { if(args.Key is Key.Up or Key.PageUp or Key.Home) CliFollow.IsChecked=false; }
    private void CliScrolled(object sender,ScrollChangedEventArgs args)
    { if(args.VerticalChange<0 && args.ExtentHeightChange==0) CliFollow.IsChecked=false; }
    private void CliRowsChanged(object? sender,System.Collections.Specialized.NotifyCollectionChangedEventArgs args)
    {
        if(cliScrollQueued) return;
        cliScrollQueued=true;
        Dispatcher.BeginInvoke(()=>
        {
            cliScrollQueued=false;
            if(IsLoaded && CliFollow.IsChecked==true && CliLog.Items.Count>0) CliLog.ScrollIntoView(CliLog.Items[^1]);
        },DispatcherPriority.Background);
    }
    private void CopyCliLog(object sender,RoutedEventArgs args)
    {
        if(Model is not { } model || model.Log.Count==0) return;
        try { Clipboard.SetText(string.Join(Environment.NewLine,model.Log.Select(line=>line.Text))); }
        catch(System.Runtime.InteropServices.ExternalException) { ShowLogError("Буфер обмена занят. Повторите копирование."); }
    }
    private void LogKey(object sender, KeyEventArgs args) { if (args.Key is Key.Up or Key.PageUp or Key.Home) Model?.RunLog.UserScrolledUp(); }
    private void LogScrolled(object sender, ScrollChangedEventArgs args)
    { if (args.VerticalChange < 0 && StageLogList.IsMouseCaptureWithin) Model?.RunLog.UserScrolledUp(); }
    private void JumpToLatest(object sender, RoutedEventArgs args) => Model?.RunLog.JumpToLatest();
    private void CopyLog(object sender, RoutedEventArgs args)
    {
        if (Model?.RunLog.CopyVisibleText() is { Length: > 0 } text)
            try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.ExternalException) { ShowLogError("Буфер обмена занят. Повторите копирование."); }
    }
    private void CopyRunId(object sender, RoutedEventArgs args)
    {
        if (Model?.ResultRunId is { Length: > 0 } text)
            try { Clipboard.SetText(text); } catch (System.Runtime.InteropServices.ExternalException) { ShowLogError("Буфер обмена занят. Повторите копирование."); }
    }

    private void RunIdUpdated(object sender, System.Windows.Data.DataTransferEventArgs args)
    {
        var id = ((TextBlock)sender).Text;
        if (id == detailsRunId || ResultDetails is null) return;
        detailsRunId = id;
        StageGraphView?.CollapseGroups();
        ResultDetails.IsExpanded = false;
        ArtifactsToggle.IsChecked = false;
        if (Model is { } model) model.ServiceArtifactsExpanded = false;
    }
    private void OpenLog(object sender, RoutedEventArgs args)
    {
        try
        {
            if (Model is { } model && model.RunLog.GetOpenablePath(model.RunLog.SelectedStageId) is { } path)
                Process.Start(new ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or Win32Exception or ArgumentException)
        { ShowLogError("Не удалось открыть файл журнала."); }
    }
    private async void RefreshLog(object sender, RoutedEventArgs args)
    {
        if (Model is not { } model) return;
        if(model.IsRemoteMode && model.RemoteRefreshRequested is { } refresh) { await refresh(); return; }
        await model.RefreshRunAsync(CancellationToken.None); await model.RunLog.ReadNextPageAsync(CancellationToken.None);
    }
    private void ShowLogError(string message) => MessageBox.Show(Window.GetWindow(this), message, "Журнал", MessageBoxButton.OK, MessageBoxImage.Information);
    private RunViewModel? Model => DataContext as RunViewModel;
    private void PipelineSelected(object sender, SelectionChangedEventArgs args)
    {
        // Refreshing ItemsSource must not write its temporary empty selection back to the model.
        if (sender is ComboBox { SelectedItem: string pipeline } picker &&
            (picker.IsDropDownOpen || picker.IsKeyboardFocusWithin) && Model is { } model)
            model.SelectedPipeline = pipeline;
    }
    private async void Check(object sender, RoutedEventArgs e) { if (Model is { } model) await model.CheckAsync(CancellationToken.None); }
    private async void ShowPlan(object sender, RoutedEventArgs e) { if (Model is { } model) await model.ShowPlanAsync(CancellationToken.None, model.IsPartialPipeline); }
    private async void Start(object sender, RoutedEventArgs e) { if (Model is { } model) await model.StartWithCheckAsync(CancellationToken.None); }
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
