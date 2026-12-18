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
    private readonly CiProviderClient client = new();
    private readonly RemoteLaunchStore launches = new();
    private readonly DispatcherTimer timer = new() { Interval = TimeSpan.FromSeconds(5) };
    private RemoteWorkspace? workspace;
    private CancellationTokenSource? observationRequest;
    private CiProjectLink? project;
    private string? token;
    private string? focusedPipeline;
    private string? pinnedPipeline;
    private string? selectedRun;
    private string? consoleJob;
    private bool manualConsole;
    private RemoteRunSource? source;
    private RemoteRunSnapshot? snapshot;
    private RunViewModel? display;
    private RunView? runDisplay;
    private RunView RunDisplay
    {
        get
        {
            if(runDisplay is not null) return runDisplay;
            runDisplay=new RunView();
            RunDisplayHost.Content=runDisplay;
            RegisterName("RunDisplay",runDisplay);
            return runDisplay;
        }
    }
    private bool working,observing;
    private long observationVersion;
    private bool replacingRows;
    private DateTimeOffset? updated;
    private bool launchUnknown;
    private int historyPages = 1;
    private long detailsVersion;
    private string? providerImage;
    private bool historyMode;
    private DirectRunsView? direct;
    private ShellViewModel? routingShell;

    internal static bool UsesDirectSsh(ServerProfile profile) =>
        string.IsNullOrWhiteSpace(profile.CiProvider);

    private void ManageImages(object sender,RoutedEventArgs e)=>routingShell?.OpenRemoteImages();
    private bool RouteDirect(RemoteWorkspace connected)
    {
        var enabled=UsesDirectSsh(connected.Profile);
        if(!ReferenceEquals(workspace,connected))providerImage=null;
        var effective=connected.Profile.CiProvider=="GitLab"?providerImage:connected.Profile.WorkingImage;
        ProviderImageSummary.Text=$"Образ запуска CI: {effective??"Не задан"} · из {connected.Profile.CiProvider}";
        ProviderImageHeader.Visibility=HistoryMode?Visibility.Collapsed:Visibility.Visible;
        ProviderPanel.Visibility=enabled?Visibility.Collapsed:Visibility.Visible;
        DirectHost.Visibility=enabled?Visibility.Visible:Visibility.Collapsed;
        if(enabled)
        {
            timer.Stop();
            if(direct is null) { direct=new(); DirectHost.Content=direct; }
            direct.HistoryMode=HistoryMode;
        }
        return enabled;
    }

    public bool HistoryMode
    {
        get=>historyMode;
        set
        {
            historyMode=value;
            LocalModeButton.Visibility=value?Visibility.Collapsed:Visibility.Visible;
            if(Pipelines is not null)Pipelines.Visibility=Visibility.Collapsed;
            ProviderHistoryLayout.Visibility=value?Visibility.Visible:Visibility.Collapsed;
            ProviderLaunchActions.Visibility=value?Visibility.Collapsed:Visibility.Visible;
            ProviderImageHeader.Visibility=value?Visibility.Collapsed:Visibility.Visible;
            if(RunDetailsPanel is not null) RunDetailsPanel.Visibility=value?Visibility.Collapsed:Visibility.Visible;
            if(OpenHistoryResult is not null)OpenHistoryResult.Visibility=value?Visibility.Visible:Visibility.Collapsed;
            if(direct is not null) direct.HistoryMode=value;
        }
    }
    private ShellViewModel Shell => (ShellViewModel)DataContext;

    public RemoteRunsView()
    {
        InitializeComponent();
        ProviderHistoryStatus.ItemsSource=new[]{"Все","В работе","Ожидает","Успешно","Ошибка","Отменено","Пропущено"}; ProviderHistoryStatus.SelectedIndex=0;
        DataContextChanged+=(_,_)=>BindRoutingShell();
        Loaded+=async(_,_)=> { BindRoutingShell(); await ObserveAsync(true); StartTimerIfCurrent(); };
        IsVisibleChanged += async (_, _) =>
        {
            if (!IsVisible) { timer.Stop(); observationRequest?.Cancel(); ++detailsVersion; ++observationVersion; CancelProviderHistoryDetails(); return; }
            await ObserveAsync(true);
            StartTimerIfCurrent();
        };
        Unloaded += (_,_) => { timer.Stop(); observationRequest?.Cancel(); ++detailsVersion; ++observationVersion; CancelProviderHistoryDetails(); display?.Dispose(); display=null; workspace=null; if(routingShell is not null) routingShell.PropertyChanged-=RoutingChanged; routingShell=null; };
        timer.Tick += async (_,_) => await ObserveAsync(false);
    }

    private void BindRoutingShell()
    {
        if(ReferenceEquals(routingShell,DataContext)) return;
        CancelProviderHistoryDetails();
        if(routingShell is not null) routingShell.PropertyChanged-=RoutingChanged;
        routingShell=DataContext as ShellViewModel;
        if(routingShell is not null) routingShell.PropertyChanged+=RoutingChanged;
        if(routingShell?.RemoteWorkspace is null) timer.Stop();
    }
    private void StartTimerIfCurrent()
    {
        if(IsLoaded && IsVisible && DataContext is ShellViewModel { RemoteWorkspace: { } connected } &&
            !connected.Connection.IsCancellationRequested && !UsesDirectSsh(connected.Profile)) timer.Start();
    }
    private async void RoutingChanged(object? sender,System.ComponentModel.PropertyChangedEventArgs e)
    {
        if(e.PropertyName!=nameof(ShellViewModel.RemoteServer)) return;
        if(!ReferenceEquals(workspace,routingShell?.RemoteWorkspace))
        {
            observationRequest?.Cancel();
            CancelProviderHistoryDetails();
        }
        if(!IsVisible)return;
        await ObserveAsync(true);
        StartTimerIfCurrent();
    }

    private void Local(object sender,RoutedEventArgs e)
    {
        if (HistoryMode) Shell.ReturnToLocal();
        else Shell.ShowLocalRunMode();
    }
    private async void Refresh(object sender,RoutedEventArgs e) => await ObserveAsync(true);
    private async void LoadOlder(object sender,RoutedEventArgs e)
    {
        if (working) return;
        historyPages++;
        await ObserveAsync(false);
    }
    private bool Current(RemoteWorkspace value) => IsLoaded && IsVisible && DataContext is ShellViewModel shell && ReferenceEquals(value,shell.RemoteWorkspace) && !value.Connection.IsCancellationRequested;
    private bool DetailsCurrent(RemoteWorkspace value,long version) => Current(value) && version==detailsVersion;

    private void ClearDetails()
    {
        ++detailsVersion;
        selectedRun=null;
        consoleJob=null;
        manualConsole=false;
        replacingRows=true;
        ManagedRuns.ItemsSource=null;
        ConsoleJobs.ItemsSource=null;
        Jobs.ItemsSource=null;
        replacingRows=false;
        ManagedRuns.Visibility=Visibility.Collapsed;
        ConsoleChoice.Visibility=Visibility.Collapsed;
        CiDetails.Visibility=Visibility.Collapsed;
        display?.ClearRemoteRun();
        RunStatus.Text="";
    }

    private async Task ObserveAsync(bool loadReferences)
    {
        if (DataContext is not ShellViewModel shell || shell.RemoteWorkspace is not { } connected || working || observing) return;
        if(RouteDirect(connected)) return;
        observing=true;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(connected.Connection);
        observationRequest = request;
        var version=observationVersion;
        bool ObservationCurrent()=>Current(connected) && version==observationVersion;
        try
        {
            if (!ReferenceEquals(workspace,connected))
            {
                CancelProviderHistoryDetails();
                ClearDetails();
                display?.Dispose();
                display=null;
                RunDisplay.DataContext=null;
                workspace=connected;providerImage=null;
                focusedPipeline=null;
                pinnedPipeline=null;
                updated=null;
                launchUnknown=false;
                historyPages=1;
                project=null;
                token=null;
                source=null;
                snapshot=new(connected.Ssh);
                Pipelines.ItemsSource=null; historyRows=[]; ProviderHistory.ItemsSource=null;ProviderHistoryDetails.Visibility=Visibility.Collapsed;
                References.ItemsSource=null;
                if(shell.Documents is { } documents && shell.EnvironmentSettings is { } environment)
                {
                    display=new(documents,environment);
                    display.ClearRemoteRun();
                    display.RemoteArtifactLoader=(run,artifact,ct)=>snapshot.DownloadFolderAsync(run,artifact,ct);
                    display.RemoteDetailLoader = snapshot.DownloadDetailAsync;
                    RunDisplay.DataContext=display;
                    display.RemoteRefreshRequested=()=>ObserveAsync(false);
                }
                if(!HistoryMode)
                {
                    var receipt=launches.Read(connected.Profile);
                    pinnedPipeline=receipt?.PipelineId;
                    launchUnknown=receipt?.Unknown==true;
                }
            }
            LaunchPanel.Visibility=HistoryMode || string.IsNullOrEmpty(connected.Profile.ProjectUrl)?Visibility.Collapsed:Visibility.Visible;
            if(!HistoryMode && shell.TakeRemoteResult(false) is {} requested)
            { pinnedPipeline=requested;launchUnknown=false; }
            Pipelines.Visibility=!HistoryMode && launchUnknown?Visibility.Visible:Visibility.Collapsed;
            ResolveUnknown.Visibility=launchUnknown?Visibility.Visible:Visibility.Collapsed;
            ResolveUnknown.IsEnabled=launchUnknown && Pipelines.SelectedItem is CiPipeline;
            if(project is null && !string.IsNullOrWhiteSpace(connected.Profile.ProjectUrl))
            {
                try
                {
                    var pair=await ServersView.OpenProviderAsync(client,connected.Profile,request.Token);
                    if(!ObservationCurrent()) return;
                    (project,token)=pair;
                    source=new(connected.Ssh,connected.Profile.StateRoot,RemoteRunSource.CanonicalProject(project),project.Provider.ToString().ToLowerInvariant());
                }
                catch(Exception error) when(HistoryMode && connected.Profile.CiProvider==nameof(CiProvider.GitLab) && Expected(error))
                {
                    var link=CiProjectLink.Resolve(connected.Profile.ProjectUrl,CiProvider.GitLab);
                    source=new(connected.Ssh,connected.Profile.StateRoot,RemoteRunSource.CanonicalProject(link),"gitlab");
                    var runs=await source.ListAsync(null,request.Token);
                    if(!ObservationCurrent()) return;
                    await DisplayAsync(connected,RemoteRunSource.HistoryPipelines(runs),request.Token,runs);
                    if(ObservationCurrent()) Status.Text="История v8-ci с сервера · GitLab API недоступен.";
                    return;
                }
            }
            if(project is null || token is null) { Status.Text="Подключите проект GitLab или GitFlic в карточке сервера."; return; }
            if(!HistoryMode && connected.Profile.CiProvider=="GitLab" && (loadReferences||providerImage is null))
            {
                try{await ReadProviderImageAsync(connected,request.Token);}
                catch(Exception error) when(Expected(error)){if(ObservationCurrent())Status.Text=error.Message;}
                if(!ObservationCurrent())return;
            }
            if(!HistoryMode && (loadReferences || References.ItemsSource is null))
            {
                var references=await client.ListRefsAsync(project,token,request.Token);
                if(!ObservationCurrent()) return;
                var prior=References.SelectedItem as CiRef;
                References.ItemsSource=references;
                References.SelectedItem=references.FirstOrDefault(item=>item==prior) ?? references.FirstOrDefault(item=>!item.IsTag && item.Name==project.DefaultBranch) ?? references.FirstOrDefault();
            }
            var pipelines=await client.ListPipelinesAsync(project,token,request.Token,HistoryMode?historyPages:1);
            if(!ObservationCurrent()) return;
            var pinned=pinnedPipeline ?? (HistoryMode?focusedPipeline:null);
            if(pinned is not null && !pipelines.Any(item=>item.Id==pinned))
            {
                var found=await client.GetPipelineAsync(project,token,pinned,request.Token);
                if(!ObservationCurrent()) return;
                if(found is not null) pipelines=[found,..pipelines];
                else if(!HistoryMode){ClearDetails();Status.Text="Выбранный pipeline недоступен. Откройте другой запуск из истории.";return;}
            }
            HistoryOlder.Visibility=HistoryMode && historyPages<500 && pipelines.Count==historyPages*100?Visibility.Visible:Visibility.Collapsed;
            Older.Visibility=Visibility.Collapsed;
            var visible=RemoteRunSelection.Visible(pipelines,HistoryMode,launchUnknown,pinnedPipeline);
            if(HistoryMode)Status.Text="";
            var selected=await DisplayAsync(connected,visible,request.Token);
            if(!ObservationCurrent()) return;
            updated=DateTimeOffset.Now;
            if(!HistoryMode||selected is null)Status.Text=launchUnknown?"Исход запуска неизвестен. Выберите нужный pipeline и подтвердите его. Повторный запуск заблокирован.":
                selected is null ? HistoryMode?"Завершённых сборок пока нет.":"Нет текущей сборки. Выберите ветку и запустите CI.":HistoryMode?"":$"Обновлено в {updated:HH:mm:ss} · автоматически каждые 5 секунд";
        }
        catch(OperationCanceledException) { }
        catch(Exception error) when(Expected(error))
        {
            if(ObservationCurrent()) Status.Text=(updated is { } time?$"Показаны данные на {time:HH:mm:ss}. ":"")+error.Message;
        }
        finally
        {
            observationRequest=null; observing=false;
            if(!working && ObservationCurrent()) LaunchButton.IsEnabled=!launchUnknown && project is not null && References.SelectedItem is CiRef && (connected.Profile.CiProvider!="GitLab"||providerImage is not null);
            if(IsLoaded && IsVisible && DataContext is ShellViewModel { RemoteWorkspace: { } current } &&
                !current.Connection.IsCancellationRequested && (request.IsCancellationRequested || !ReferenceEquals(connected,current)))
                _=Dispatcher.BeginInvoke(new Action(async()=>await ObserveAsync(true)));
        }
    }

    private async Task<CiPipeline?> DisplayAsync(RemoteWorkspace connected,IReadOnlyList<CiPipeline> rows,CancellationToken ct,IReadOnlyList<RemoteRun>? runs=null)
    {
        if(HistoryMode)
        {
            historyRows=rows;ApplyProviderHistoryFilter();
            var historySelected=ProviderHistory.SelectedItem as CiPipeline;
            if(historySelected is not null)_=ReadProviderHistoryDetailsAsync(connected,historySelected,runs);
            return historySelected;
        }
        var unknownCandidate=launchUnknown?(Pipelines.SelectedItem as CiPipeline)?.Id:null;
        var selected=launchUnknown?null:rows.FirstOrDefault(item=>item.Id==(pinnedPipeline ?? (HistoryMode?focusedPipeline:null))) ?? rows.FirstOrDefault();
        replacingRows=true;
        Pipelines.ItemsSource=rows;
        Pipelines.SelectedItem=launchUnknown?rows.FirstOrDefault(item=>item.Id==unknownCandidate):selected;
        OpenHistoryResult.IsEnabled=HistoryMode&&selected is not null;
        ResolveUnknown.IsEnabled=launchUnknown && Pipelines.SelectedItem is CiPipeline;
        ActivePipelines.ItemsSource=rows;
        ActivePipelines.SelectedItem=selected;
        ActivePipelines.Visibility=!HistoryMode && !launchUnknown && rows.Count>1?Visibility.Visible:Visibility.Collapsed;
        replacingRows=false;
        if(selected is null) { focusedPipeline=null; ClearDetails(); return null; }
        if(focusedPipeline!=selected.Id) ClearDetails();
        focusedPipeline=selected.Id;
        await LoadDetailsAsync(connected,selected,ct,runs);
        return selected;
    }

    private async Task LoadDetailsAsync(RemoteWorkspace connected,CiPipeline pipeline,CancellationToken ct,IReadOnlyList<RemoteRun>? prefetched=null)
    {
        if(HistoryMode) return;
        var version=++detailsVersion;
        var gitLab=project?.Provider==CiProvider.GitLab;
        var attempts=project is not null && token is not null?await client.ListJobsAsync(project,token,pipeline,ct,includeRetried:gitLab):[];
        if(!DetailsCurrent(connected,version)) return;
        var jobs=gitLab?GitLabReportFailure.CurrentJobs(attempts):attempts;
        var ordered=RemoteRunSelection.Chronological(jobs);
        replacingRows=true;
        Jobs.ItemsSource=ordered;
        var selectedJob=RemoteRunSelection.ConsoleJob(ordered,manualConsole?consoleJob:null);
        ConsoleJobs.ItemsSource=ordered;
        ConsoleJobs.SelectedItem=selectedJob;
        consoleJob=selectedJob?.Id;
        replacingRows=false;
        ConsoleChoice.Visibility=jobs.Count>1?Visibility.Visible:Visibility.Collapsed;
        CiDetails.Visibility=jobs.Count>0?Visibility.Visible:Visibility.Collapsed;
        RunStatus.Text=$"Сборка #{pipeline.LocalId} · {pipeline.Ref} · CI: {pipeline.Status}";
        string? selectedTrace=null;
        try { selectedTrace=await LoadConsoleAsync(connected,selectedJob,version,ct); }
        catch(Exception error) when(Expected(error) || error is OperationCanceledException && !ct.IsCancellationRequested)
        { if(DetailsCurrent(connected,version)) display?.SetRemoteConsole(error.Message,selectedJob?.Name ?? "CI"); }
        if(!DetailsCurrent(connected,version)) return;
        IReadOnlyList<RemoteRun> runs=[];
        if(source is not null)
        {
            try { runs=prefetched?.Where(run=>run.PipelineId==pipeline.Id).ToArray() ?? await source.ListAsync(pipeline.Id,ct); }
            catch(Exception error) when(Expected(error))
            {
                if(DetailsCurrent(connected,version))
                {
                    RunStatus.Text+=" · Состояние v8-ci недоступно: "+error.Message;
                    display?.RemoteStateUnavailable();
                }
                return;
            }
        }
        if(!DetailsCurrent(connected,version)) return;
        var choices=runs.OrderByDescending(run=>run.StartedAt).ToArray();
        var run=choices.FirstOrDefault(item=>item.Id==selectedRun) ?? (choices.Length==1 || choices.All(item=>item.StartedAt is not null)?choices.FirstOrDefault():null);
        string? reportFailure=null;
        if(project is { Provider:CiProvider.GitLab } gitLabProject && token is { } credential &&
            (choices.Length==0 || run is not null &&
            GitLabReportFailure.MatchesLatestRun(run,choices) && GitLabReportFailure.CanSupplement(run)) &&
            GitLabReportFailure.FirstFailedReportJob(attempts) is { } failedReport)
        {
            reportFailure=failedReport.Id==selectedJob?.Id
                ?GitLabReportFailure.Describe(selectedTrace,credential)
                :await ReadGitLabReportFailureAsync(gitLabProject,credential,failedReport,ct);
            if(!DetailsCurrent(connected,version)) return;
        }
        replacingRows=true;
        ManagedRuns.ItemsSource=choices;
        ManagedRuns.SelectedItem=run;
        ManagedRuns.Visibility=choices.Length>1?Visibility.Visible:Visibility.Collapsed;
        replacingRows=false;
        if(run is not null && snapshot is not null && display is not null)
        {
            if(selectedRun!=run.Id) display.ClearRemoteRun(true);
            selectedRun=run.Id;
            try
            {
                var local=await snapshot.RefreshAsync(run,display.RunLog.SelectedStageId,ct);
                if(!DetailsCurrent(connected,version)) return;
                await display.ObserveRemoteAsync(local,pipeline.Ref,token is null?[]:[token],ct,snapshot.LogsReset,reportFailure:reportFailure);
                if(!DetailsCurrent(connected,version)) return;
                if(display.ResultIssues.FirstOrDefault(issue=>!issue.Warning) is { } failure)
                    RunStatus.Text+=$" · {failure.Step}: {failure.Message}";
            }
            catch(Exception error) when(Expected(error))
            {
                if(!DetailsCurrent(connected,version)) return;
                display.RemoteStateUnavailable();
                RunStatus.Text+=" · Не удалось обновить результаты v8-ci: "+error.Message;
            }
        }
        else
        {
            selectedRun=null;
            if(choices.Length>1){display?.ClearRemoteRun(true);RunStatus.Text+=" · Выберите запуск v8-ci.";}
            else
            {
                var terminal=RemoteRunSelection.Terminal(pipeline.Status);
                display?.RemoteStageLogsUnavailable(terminal);
                RunStatus.Text+=terminal?" · Сохранённое состояние v8-ci на сервере не найдено.":" · Ожидаем состояние v8-ci на сервере.";
                if(reportFailure is not null) RunStatus.Text+=" · "+reportFailure;
            }
        }
        if(!DetailsCurrent(connected,version)) return;
        // Clearing a missing managed run must not clear the independent CI console.
        if(display?.Log.Count==0) await LoadConsoleAsync(connected,selectedJob,version,ct);
    }

    private async Task<string?> LoadConsoleAsync(RemoteWorkspace connected,CiJob? job,long version,CancellationToken? ct=null)
    {
        var text=job is not null && project is not null && token is not null?await client.GetJobLogAsync(project,token,job,ct ?? connected.Connection):null;
        if(!DetailsCurrent(connected,version) || consoleJob!=job?.Id) return null;
        var consoleText=text??"Журнал команды CLI ещё недоступен. Ожидаем запуск задания CI.";
        if(token is not null) consoleText=consoleText.Replace(token,"[скрыто]",StringComparison.Ordinal);
        display?.SetRemoteConsole(consoleText,job?.Name ?? "CI");
        return text;
    }

    private async Task ChoosePipelineAsync(CiPipeline pipeline)
    {
        if(working || replacingRows || workspace is not { } connected) return;
        if(launchUnknown) { ResolveUnknown.IsEnabled=true; return; }
        ++observationVersion;
        working=true;
        try
        {
            if(focusedPipeline!=pipeline.Id) ClearDetails();
            focusedPipeline=pipeline.Id;
            if(!HistoryMode) pinnedPipeline=pipeline.Id;
            await LoadDetailsAsync(connected,pipeline,connected.Connection);
        }
        catch(OperationCanceledException) { }
        catch(Exception error) when(Expected(error)) { if(Current(connected)) Status.Text=error.Message; }
        finally { working=false; }
    }
    private async void SelectPipeline(object sender,SelectionChangedEventArgs e)
    {
        OpenHistoryResult.IsEnabled=HistoryMode&&Pipelines.SelectedItem is CiPipeline;
        if(HistoryMode && !replacingRows && Pipelines.SelectedItem is CiPipeline historyPipeline)focusedPipeline=historyPipeline.Id;
        if(!HistoryMode && !replacingRows && Pipelines.SelectedItem is CiPipeline pipeline) await ChoosePipelineAsync(pipeline);
    }
    internal void OpenSelectedHistoryResult()
    {
        if(HistoryMode && !working && ProviderHistory.SelectedItem is CiPipeline pipeline && workspace is {} connected)
            Shell.OpenRemoteResults(connected,pipeline.Id,false);
    }
    private void OpenHistoryResultClick(object sender,RoutedEventArgs e)=>OpenSelectedHistoryResult();
    private void OpenHistoryResultDoubleClick(object sender,System.Windows.Input.MouseButtonEventArgs e)
    {
        if(ItemsControl.ContainerFromElement(ProviderHistory,e.OriginalSource as DependencyObject) is ListBoxItem)OpenSelectedHistoryResult();
    }
    private void OpenHistoryResultKey(object sender,System.Windows.Input.KeyEventArgs e)
    { if(e.Key==System.Windows.Input.Key.Enter && HistoryMode){OpenSelectedHistoryResult();e.Handled=true;} }
    private async void SelectActive(object sender,SelectionChangedEventArgs e)
    { if(!replacingRows && ActivePipelines.SelectedItem is CiPipeline pipeline) await ChoosePipelineAsync(pipeline); }
    private async void ConfirmUnknown(object sender,RoutedEventArgs e)
    {
        if(working || !launchUnknown || workspace is not { } connected || Pipelines.SelectedItem is not CiPipeline pipeline) return;
        ++observationVersion;
        launches.Store(connected.Profile,new(pipeline.Id,false));
        launchUnknown=false;
        pinnedPipeline=pipeline.Id;
        await ObserveAsync(false);
    }
    private async void SelectManagedRun(object sender,SelectionChangedEventArgs e)
    {
        if(working || replacingRows || ManagedRuns.SelectedItem is not RemoteRun run || workspace is not { } connected) return;
        if(selectedRun!=run.Id) display?.ClearRemoteRun(true);
        selectedRun=run.Id;
        var pipeline=(ActivePipelines.SelectedItem ?? Pipelines.SelectedItem) as CiPipeline;
        if(pipeline is not null) await ChoosePipelineAsync(pipeline);
    }
    private async void SelectConsole(object sender,SelectionChangedEventArgs e)
    {
        if(working || replacingRows || ConsoleJobs.SelectedItem is not CiJob job || workspace is not { } connected) return;
        ++observationVersion;
        consoleJob=job.Id;
        manualConsole=true;
        working=true;
        var version=++detailsVersion;
        try { await LoadConsoleAsync(connected,job,version); }
        catch(OperationCanceledException) { }
        catch(Exception error) when(Expected(error)) { if(Current(connected)) display?.SetRemoteConsole(error.Message,job.Name); }
        finally { working=false; }
    }

    private async Task ReadProviderImageAsync(RemoteWorkspace connected,CancellationToken? ct=null)
    {
        providerImage=null;ProviderImageSummary.Text="Образ запуска CI: не задан · из GitLab";
        if(project is null||token is null)throw new IOException("Подключите проект GitLab.");
        var variable=await client.ReadImageVariableAsync(project,token,"*",ct ?? connected.Connection);
        if(string.IsNullOrWhiteSpace(variable.Value))throw new IOException("В GitLab не задана переменная CI-образа.");
        if(!Current(connected) || ct?.IsCancellationRequested == true)return;
        providerImage=variable.Value;ProviderImageSummary.Text="Образ запуска CI: "+providerImage+" · из GitLab";
    }
    private async void Launch(object sender,RoutedEventArgs e)
    {
        if (working || launchUnknown || HistoryMode || workspace is not { } connected || project is null || token is null || References.SelectedItem is not CiRef reference) return;
        var launchProject = project;
        var launchToken = token;
        if (MessageBox.Show(Window.GetWindow(this),$"Проект: {project.WebUrl}\n{(reference.IsTag ? "Тег" : "Ветка")}: {reference.Name}",
            "Запустить CI",MessageBoxButton.OKCancel,MessageBoxImage.Question,MessageBoxResult.Cancel) != MessageBoxResult.OK) return;
        ++observationVersion;
        ++detailsVersion;
        working = true;
        var dispatched=false;
        LaunchButton.IsEnabled = false;
        try
        {
            if (launchProject.Provider == CiProvider.GitLab)
            {
                await ReadProviderImageAsync(connected);
                if (!Current(connected)) return;
                await ServerDirectRun.PrepareGitLabAllureLocksAsync(connected.Profile, connected.Ssh, client,
                    launchProject, launchToken, reference, () => Current(connected), connected.Connection);
            }
            if(!Current(connected))return;
            if (!launches.TryBegin(connected.Profile))
            {
                launchUnknown = true;
                if(Current(connected)) ClearDetails();
                Status.Text = "Проверьте результат предыдущего запуска перед повтором.";
                return;
            }
            dispatched=true;
            var result = await client.CreatePipelineAsync(launchProject,launchToken,reference,connected.Connection);
            if (result.OutcomeUnknown || result.Id is null)
            {
                launchUnknown = true;
                if(Current(connected)) ClearDetails();
                if (Current(connected)) Status.Text = "Исход запуска неизвестен. Проверьте свежие запуски перед повтором.";
                return;
            }
            launches.Store(connected.Profile,new RemoteLaunchReceipt(result.Id,false));
            if (!Current(connected)) return;
            ClearDetails();
            pinnedPipeline = result.Id;
            focusedPipeline = result.Id;
            Status.Text = $"Pipeline {result.Id} создан.";
        }
        catch (OperationCanceledException) { launchUnknown = dispatched; if(dispatched&&Current(connected)) ClearDetails(); }
        catch (HttpRequestException error) when (error.StatusCode is >= System.Net.HttpStatusCode.BadRequest and < System.Net.HttpStatusCode.InternalServerError)
        {
            if (dispatched) launches.Store(connected.Profile,new RemoteLaunchReceipt(focusedPipeline,false));
            if (Current(connected)) Status.Text = error.Message;
            if (!dispatched) return;
        }
        catch (Exception error) when (Expected(error))
        {
            launchUnknown = dispatched;
            if (Current(connected)) { if(dispatched)ClearDetails(); Status.Text = error.Message; }
            if (!dispatched) return;
        }
        finally { working = false; LaunchButton.IsEnabled = !launchUnknown && Current(connected) && (connected.Profile.CiProvider!="GitLab"||providerImage is not null); }
        if (focusedPipeline is not null) await ObserveAsync(false);
    }


    private static bool Expected(Exception error) => error is IOException or InvalidDataException or System.Text.Json.JsonException or
        HttpRequestException or InvalidOperationException or ArgumentException or TimeoutException or Renci.SshNet.Common.SshException;
}
