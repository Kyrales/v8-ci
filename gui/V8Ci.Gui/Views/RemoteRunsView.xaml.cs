using System.IO;
using System.Net.Http;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Views;

public partial class RemoteRunsView : UserControl
{
    private sealed record Stage(string Name,string Status,string? Runner,CiJob? Job,RemoteRun? Run);
    private readonly CiProviderClient client = new();
    private readonly RemoteLaunchStore launches = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(8) };
    private RemoteWorkspace? workspace;
    private CiProjectLink? project;
    private string? token;
    private string? focusedPipeline;
    private RemoteRunSource? source;
    private bool refreshing;
    private bool working;
    private bool replacingRows;
    private DateTimeOffset? updated;
    private bool launchUnknown;
    private int historyPages = 1;

    public bool HistoryMode { get; set; }
    private ShellViewModel Shell => (ShellViewModel)DataContext;

    public RemoteRunsView()
    {
        InitializeComponent();
        IsVisibleChanged += async (_, _) =>
        {
            if (!IsVisible) { timer.Stop(); return; }
            await ObserveAsync(true);
            if (IsVisible && !HistoryMode) timer.Start();
        };
        Unloaded += (_,_) => timer.Stop();
        timer.Tick += async (_,_) => await ObserveAsync(false);
    }

    private void Local(object sender,RoutedEventArgs e) => Shell.ReturnToLocal();
    private async void Refresh(object sender,RoutedEventArgs e) => await ObserveAsync(true);
    private async void LoadOlder(object sender,RoutedEventArgs e)
    {
        if (working) return;
        historyPages++;
        await ObserveAsync(false);
    }

    private bool Current(RemoteWorkspace value) => IsVisible && ReferenceEquals(value,Shell.RemoteWorkspace) && !value.Connection.IsCancellationRequested;

    private async Task ObserveAsync(bool loadReferences)
    {
        if (DataContext is not ShellViewModel shell || shell.RemoteWorkspace is not { } connected) return;
        if (working) return;
        var newWorkspace = !ReferenceEquals(workspace,connected);
        if (newWorkspace)
        {
            workspace = connected;
            focusedPipeline = null;
            updated = null;
            launchUnknown = false;
            historyPages = 1;
            project = null;
            token = null;
            source = null;
            Pipelines.ItemsSource = null;
            Stages.ItemsSource = null;
            Graph.Visibility = Visibility.Collapsed;
            Log.Clear();
            References.ItemsSource = null;
        }
        LaunchPanel.Visibility = HistoryMode || string.IsNullOrEmpty(connected.Profile.ProjectUrl) ? Visibility.Collapsed : Visibility.Visible;
        LaunchButton.IsEnabled = false;
        working = true;
        refreshing = true;
        try
        {
            if (newWorkspace && !HistoryMode)
            {
                var receipt = launches.Read(connected.Profile);
                focusedPipeline = receipt?.PipelineId;
                launchUnknown = receipt?.Unknown == true;
            }
            if (project is null && !string.IsNullOrWhiteSpace(connected.Profile.ProjectUrl))
            {
                try
                {
                    var pair = await ServersView.OpenProviderAsync(client,connected.Profile,connected.Connection);
                    if (!Current(connected)) return;
                    (project,token) = pair;
                    source = new RemoteRunSource(connected.Ssh,connected.Profile.StateRoot,
                        RemoteRunSource.CanonicalProject(project),project.Provider.ToString().ToLowerInvariant());
                }
                catch (Exception error) when (HistoryMode && connected.Profile.CiProvider == nameof(CiProvider.GitLab) && Expected(error))
                {
                    if (!Current(connected)) return;
                    var link = CiProjectLink.Resolve(connected.Profile.ProjectUrl,CiProvider.GitLab);
                    source = new RemoteRunSource(connected.Ssh,connected.Profile.StateRoot,
                        RemoteRunSource.CanonicalProject(link),"gitlab");
                    var runs = await source.ListAsync(null,connected.Connection);
                    if (!Current(connected)) return;
                    Older.Visibility = Visibility.Collapsed;
                    await DisplayAsync(connected,RemoteRunSource.HistoryPipelines(runs),runs);
                    if (!Current(connected)) return;
                    Status.Text = runs.Any(run => run.Phase == "terminal")
                        ? "История v8-ci с сервера · GitLab API недоступен."
                        : "На сервере нет завершённых запусков v8-ci · GitLab API недоступен.";
                    return;
                }
            }
            if (project is null || token is null)
            {
                Status.Text = "Подключите проект GitLab или GitFlic в карточке сервера.";
                return;
            }
            if (!HistoryMode && (loadReferences || References.ItemsSource is null))
            {
                var references = await client.ListRefsAsync(project,token,connected.Connection);
                if (!Current(connected)) return;
                var previous = References.SelectedItem as CiRef;
                References.ItemsSource = references;
                References.SelectedItem = references.FirstOrDefault(item => item == previous) ??
                    references.FirstOrDefault(item => !item.IsTag && item.Name == project.DefaultBranch) ?? references.FirstOrDefault();
            }
            var pipelines = await client.ListPipelinesAsync(project,token,connected.Connection,HistoryMode ? historyPages : 1);
            if (!Current(connected)) return;
            Older.Visibility = HistoryMode && historyPages < 500 && pipelines.Count == historyPages * 100 ? Visibility.Visible : Visibility.Collapsed;
            if (focusedPipeline is { } id && !pipelines.Any(item => item.Id == id))
            {
                var focused = await client.GetPipelineAsync(project,token,id,connected.Connection);
                if (!Current(connected)) return;
                if (focused is not null) pipelines = [focused,..pipelines];
            }
            var displayed = pipelines.Where(item => !HistoryMode || IsTerminal(item.Status)).ToArray();
            var selected = await DisplayAsync(connected,displayed);
            if (!Current(connected)) return;
            updated = DateTimeOffset.Now;
            Status.Text = launchUnknown ? "Исход запуска неизвестен. Выберите нужный запуск в списке перед повтором."
                : focusedPipeline is not null && selected is null ? $"Pipeline {focusedPipeline} создан. Ожидаем данные CI."
                : displayed.Length == 0 ? "Запусков пока нет." : $"Обновлено в {updated:HH:mm:ss}";
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (Expected(error))
        {
            if (Current(connected)) Status.Text = (updated is { } time ? $"Показаны данные на {time:HH:mm:ss}. " : "") + error.Message;
        }
        finally
        {
            working = false;
            refreshing = false;
            LaunchButton.IsEnabled = !launchUnknown && Current(connected) && project is not null && References.SelectedItem is CiRef;
            if (IsVisible && !ReferenceEquals(connected,Shell.RemoteWorkspace))
                _ = Dispatcher.BeginInvoke(new Action(async () => await ObserveAsync(true)));
        }
    }

    private async Task<CiPipeline?> DisplayAsync(RemoteWorkspace connected,IReadOnlyList<CiPipeline> displayed,
        IReadOnlyList<RemoteRun>? runs = null)
    {
        var selected = launchUnknown ? null : displayed.FirstOrDefault(item => item.Id == focusedPipeline) ??
            (HistoryMode || focusedPipeline is null ? displayed.FirstOrDefault() : null);
        replacingRows = true;
        Pipelines.ItemsSource = displayed;
        Pipelines.SelectedItem = selected;
        replacingRows = false;
        if (selected is not null)
        {
            focusedPipeline = selected.Id;
            await LoadDetailsAsync(connected,selected,runs);
        }
        return selected;
    }

    private async Task LoadDetailsAsync(RemoteWorkspace connected,CiPipeline pipeline,IReadOnlyList<RemoteRun>? prefetched = null)
    {
        var jobs = project is not null && token is not null
            ? await client.ListJobsAsync(project,token,pipeline,connected.Connection) : [];
        var stages = new List<Stage>(jobs.Select(job => new Stage(job.Name,job.Status,job.Runner,job,null)));
        RemoteRun? displayRun = null;
        string message = project is null ? "Данные сервера" : "Состояние провайдера: " + pipeline.Status;
        if (source is not null)
        {
            try
            {
                var runs = prefetched is null ? await source.ListAsync(pipeline.Id,connected.Connection)
                    : prefetched.Where(run => run.PipelineId == pipeline.Id).ToArray();
                if (project is null) runs = runs.Where(run => run.Phase == "terminal").ToArray();
                displayRun = runs.LastOrDefault();
                foreach (var run in runs)
                    stages.AddRange(run.Stages.Select(stage => new Stage(stage.Id,stage.State,null,null,run)));
                message += runs.Count == 0 ? " · На выбранном сервере пока нет состояния v8-ci."
                    : " · Состояние v8-ci: " + string.Join(", ",runs.Select(item => item.Terminal ?? item.Phase).Distinct());
            }
            catch (Exception error) when (Expected(error)) { message += " · Состояние v8-ci недоступно."; }
        }
        if (!Current(connected) || focusedPipeline != pipeline.Id) return;
        Graph.Visibility = displayRun is { Plan.Count: > 0 } ? Visibility.Visible : Visibility.Collapsed;
        if (displayRun is { } graphRun)
        {
            Graph.Plan = graphRun.Plan;
            Graph.Stages = StageGraph.Build(new RunObservation(graphRun.Id,graphRun.Root,graphRun.Phase,false,graphRun.Stages,graphRun.Plan),false);
        }
        var selected = Stages.SelectedItem as Stage;
        replacingRows = true;
        Stages.ItemsSource = stages;
        Stages.SelectedItem = selected is null ? null : stages.FirstOrDefault(item => item.Name == selected.Name &&
            item.Job?.Id == selected.Job?.Id && item.Run?.Id == selected.Run?.Id);
        replacingRows = false;
        RunStatus.Text = message;
        if (Stages.SelectedItem is Stage stage) await LoadLogAsync(connected,stage);
    }

    private async void SelectPipeline(object sender,SelectionChangedEventArgs e)
    {
        if (replacingRows || refreshing || workspace is not { } connected || Pipelines.SelectedItem is not CiPipeline pipeline) return;
        focusedPipeline = pipeline.Id;
        Log.Clear();
        try
        {
            if (launchUnknown) launches.Store(connected.Profile,new RemoteLaunchReceipt(pipeline.Id,false));
            launchUnknown = false;
            LaunchButton.IsEnabled = !HistoryMode && project is not null && References.SelectedItem is CiRef;
            await LoadDetailsAsync(connected,pipeline);
        }
        catch (OperationCanceledException) { }
        catch (Exception error) when (Expected(error)) { if (Current(connected)) Status.Text = error.Message; }
    }

    private async void SelectStage(object sender,SelectionChangedEventArgs e)
    {
        if (replacingRows || workspace is not { } connected || Stages.SelectedItem is not Stage stage) return;
        try { await LoadLogAsync(connected,stage); }
        catch (OperationCanceledException) { }
        catch (Exception error) when (Expected(error)) { if (Current(connected)) Log.Text = error.Message; }
    }

    private void SelectGraphStage(object? sender,PipelineStageSelectedEventArgs e)
    {
        if (Stages.ItemsSource is IEnumerable<Stage> stages)
            Stages.SelectedItem = stages.LastOrDefault(stage => stage.Run is not null && stage.Name == e.StageId);
    }

    private async Task LoadLogAsync(RemoteWorkspace connected,Stage stage)
    {
        var text = stage.Run is { } run && source is not null ? await source.ReadLogAsync(run,stage.Name,connected.Connection)
            : stage.Job is { } job && project is not null && token is not null
                ? await client.GetJobLogAsync(project,token,job,connected.Connection) : null;
        if (Current(connected) && ReferenceEquals(Stages.SelectedItem,stage))
            Log.Text = text is null ? "Журнал для этого этапа ещё недоступен." : (token is null ? text : text.Replace(token,"[скрыто]",StringComparison.Ordinal));
    }

    private async void Launch(object sender,RoutedEventArgs e)
    {
        if (working || launchUnknown || HistoryMode || workspace is not { } connected || project is null || token is null || References.SelectedItem is not CiRef reference) return;
        if (MessageBox.Show(Window.GetWindow(this),$"Проект: {project.WebUrl}\n{(reference.IsTag ? "Тег" : "Ветка")}: {reference.Name}",
            "Запустить CI",MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        working = true;
        LaunchButton.IsEnabled = false;
        try
        {
            if (!launches.TryBegin(connected.Profile))
            {
                launchUnknown = true;
                Status.Text = "Проверьте результат предыдущего запуска перед повтором.";
                return;
            }
            var result = await client.CreatePipelineAsync(project,token,reference,connected.Connection);
            if (result.OutcomeUnknown || result.Id is null)
            {
                launchUnknown = true;
                if (Current(connected)) Status.Text = "Исход запуска неизвестен. Проверьте свежие запуски перед повтором.";
                return;
            }
            launches.Store(connected.Profile,new RemoteLaunchReceipt(result.Id,false));
            if (!Current(connected)) return;
            focusedPipeline = result.Id;
            Status.Text = $"Pipeline {result.Id} создан.";
        }
        catch (OperationCanceledException) { launchUnknown = true; }
        catch (HttpRequestException error) when (error.StatusCode is >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError)
        {
            launches.Store(connected.Profile,new RemoteLaunchReceipt(focusedPipeline,false));
            if (Current(connected)) Status.Text = error.Message;
        }
        catch (Exception error) when (Expected(error)) { launchUnknown = true; if (Current(connected)) Status.Text = error.Message; }
        finally { working = false; LaunchButton.IsEnabled = !launchUnknown && Current(connected); }
        if (focusedPipeline is not null) await ObserveAsync(false);
    }

    private static bool IsTerminal(string status) => status.ToLowerInvariant() is "success" or "failed" or "canceled" or "skipped" or "warning";
    private static bool Expected(Exception error) => error is IOException or InvalidDataException or System.Text.Json.JsonException or
        HttpRequestException or InvalidOperationException or ArgumentException or TimeoutException or Renci.SshNet.Common.SshException;
}
