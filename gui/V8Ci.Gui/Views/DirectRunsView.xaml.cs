using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Views;

public partial class DirectRunsView : UserControl
{
    private readonly DispatcherTimer timer=new() { Interval=TimeSpan.FromSeconds(5) };
    private ShellViewModel? shell;
    private RemoteWorkspace? workspace;
    private DocumentSet? documents;
    private ServerDirectRun? client;
    private RemoteRunSnapshot? snapshot;
    private RunViewModel? choices,display;
    private DirectRunSubmission? selected;
    private IReadOnlyList<string> secrets=[];
    private ServerImage? confirmedImage,oneRunImage,submittedImage;
    private bool forceImageRefresh;
    private bool working,observing,replacingRows,active,replacingImages;
    private CancellationTokenSource? observationRequest;
    private long generation;
    private string? launchFailure;
    private string observedStatus = "";
    private bool historyMode;
    public bool HistoryMode
    {
        get=>historyMode;
        set
        {
            historyMode=value;
            Parameters.Visibility=StartButton.Visibility=value?Visibility.Collapsed:Visibility.Visible;
            HistoryLayout.Visibility=value?Visibility.Visible:Visibility.Collapsed;
            Status.Visibility=value?Visibility.Collapsed:Visibility.Visible;
            LaunchActions.Visibility=value?Visibility.Collapsed:Visibility.Visible;
            CancelButton.Visibility=!value && active ? Visibility.Visible : Visibility.Collapsed;
            RunHost.Visibility=!value && selected is not null?Visibility.Visible:Visibility.Collapsed;
            History.Visibility=value?Visibility.Visible:Visibility.Collapsed;
        }
    }

    public DirectRunsView()
    {
        InitializeComponent();
        DataContextChanged+=(_,_)=>BindShell();
        Loaded+=async(_,_)=> { BindShell(); await ObserveAsync(true); StartTimerIfCurrent(); };
        Unloaded+=(_,_)=> { timer.Stop(); observationRequest?.Cancel(); UnbindShell(); Reset(); };
        IsVisibleChanged+=async(_,_)=>
        {
            if(!IsVisible) { timer.Stop(); ++generation; observationRequest?.Cancel(); ClearStageCatalog(); return; }
            await ObserveAsync(true);
            StartTimerIfCurrent();
        };
        timer.Tick+=async(_,_)=>await ObserveAsync(false);
        Images.SelectionChanged+=SelectImage;
        PartialPipeline.Checked += PartialModeChanged;
        PartialPipeline.Unchecked += PartialModeChanged;
        LaunchParameters.Expanded += EditStagesAfterResult;
        HistoryStatus.ItemsSource=new[]{"Все","В работе","Успешно","Тесты не пройдены","Ошибка","Отменено","Неизвестно"}; HistoryStatus.SelectedIndex=0;
    }

    private void StartTimerIfCurrent()
    {
        if(IsLoaded && IsVisible && shell?.RemoteWorkspace is { } connected && !connected.Connection.IsCancellationRequested) timer.Start();
    }

    private void BindShell()
    {
        if(ReferenceEquals(shell,DataContext)) return;
        UnbindShell();
        shell=DataContext as ShellViewModel;
        if(shell is not null) shell.PropertyChanged+=ShellChanged;
        if(shell?.RemoteWorkspace is null) timer.Stop();
        Reset();
    }
    private void UnbindShell() { if(shell is not null) shell.PropertyChanged-=ShellChanged; shell=null; }
    private async void ShellChanged(object? sender,PropertyChangedEventArgs e)
    {
        if(e.PropertyName is not (nameof(ShellViewModel.Documents) or nameof(ShellViewModel.RemoteServer))) return;
        ClearLaunchFailure();
        ++generation;
        observationRequest?.Cancel();
        ClearStageCatalog();
        forceImageRefresh=true;
        UpdateButtons();
        if(IsVisible) await ObserveAsync(true);
    }
    private bool Current(RemoteWorkspace connected,DocumentSet project,long version)=>
        IsLoaded && IsVisible && version==generation && ReferenceEquals(connected,shell?.RemoteWorkspace) && ReferenceEquals(project,shell?.Documents) && !connected.Connection.IsCancellationRequested;
    private void Reset()
    {
        ++generation;
        observedStatus = "";
        ClearLaunchFailure();
        ClearStageCatalog();
        if (documents is not null) documents.Changed -= SelectionInputsChanged;
        rememberedSelection = null;
        showingRunResult = false;
        ProjectTransferBar.Visibility=Visibility.Collapsed;
        choices?.Dispose(); display?.Dispose(); choices=display=null;confirmedImage=oneRunImage=submittedImage=null;
        workspace=null; documents=null; client=null; snapshot=null; selected=null; active=false; secrets=[];
        Choices.DataContext=null; RunHost.Content=null; History.ItemsSource=null; historyRows=[]; HistoryDetails.Visibility=Visibility.Collapsed; Images.ItemsSource=null;
        UpdateButtons();
    }

    private void SetObservedStatus(string message)
    {
        observedStatus = message;
        if (launchFailure is null || HistoryMode) Status.Text = message;
    }

    private void ShowLaunchFailure(string message)
    {
        launchFailure = message;
        Status.Text = message;
        Status.Visibility = Visibility.Visible;
    }

    private void ClearLaunchFailure()
    {
        if (launchFailure is null) return;
        launchFailure = null;
        Status.Text = observedStatus;
    }

    private bool ConfirmedImageCurrent()=>workspace is {} connected&&documents is {} project&&confirmedImage is {} image&&
        ImageEligible(connected.Profile, project, image, EffectiveExecutionProfile ?? "") &&
        (oneRunImage?.Id==image.Id&&oneRunImage.Reference==image.Reference||ServerRunImages.Direct(connected.Profile,LocalProjectKey.From(project)) is {} stored&&stored.Reference==image.Reference&&stored.Id==image.Id);

    private static bool ImageEligible(ServerProfile profile, DocumentSet project, ServerImage image, string? executionProfile = null)
    {
        if (image.IsCiImage) return true;
        var key = LocalProjectKey.From(project);
        if (!ServerRunImages.IsApproved(profile, key, image, false)) return false;
        if (executionProfile is null) return true;
        try { return ServerRunImages.IsApproved(profile, key, image, ServerDirectRun.RequiresEdt(project.ConfigurationPath, executionProfile) == true); }
        catch (Exception error) when (Expected(error)) { return false; }
    }
    private string? EffectiveExecutionProfile => choices?.SelectedProfile?.Name ??
        documents?.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
    private void UpdateButtons()
    {
        var connected=ReferenceEquals(workspace,shell?.RemoteWorkspace) && workspace is not null && !workspace.Connection.IsCancellationRequested;
        var project=ReferenceEquals(documents,shell?.Documents) && documents is not null;
        StartButton.IsEnabled=!working && !active && !HistoryMode && connected && project && PartialRunReady && choices?.SelectedPipeline is not null && choices.SelectedProfile is not null && ConfirmedImageCurrent() && Images.SelectedItem is ServerImage candidate && candidate.Id==confirmedImage!.Id && candidate.Reference==confirmedImage.Reference;
        CancelButton.IsEnabled=!working && active && selected is not null && connected;
        CancelButton.Visibility=!HistoryMode && active ? Visibility.Visible : Visibility.Collapsed;
        Parameters.IsEnabled=!working && !active;
        RunHost.Visibility=!HistoryMode && selected is not null?Visibility.Visible:Visibility.Collapsed;
        UpdateStageControls();
    }
    private void ChoicesChanged(object? sender,PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(RunViewModel.SelectedProfile) or nameof(RunViewModel.SelectedPipeline))
            SelectionInputsChanged(sender, e);
        UpdateButtons();
        UpdateImageSummary();
    }
    private void UpdateImageSummary()
    {
        var image = active ? submittedImage : Images.SelectedItem as ServerImage;
        var label = image?.Reference ?? "Не выбран";
        if (!active && workspace is { } connected && documents is { } project)
        {
            if (image is not null && !ImageEligible(connected.Profile, project, image, EffectiveExecutionProfile ?? ""))
                label += " · Требуется повторная проверка";
            else if (image is null && ServerRunImages.Direct(connected.Profile, LocalProjectKey.From(project)) is { } saved)
                label = saved.Reference + " · Образ недоступен или требуется повторная проверка";
        }
        RunImageSummary.Text = $"Образ запуска CI: {choices?.EffectiveProfileName ?? "—"} · {label}";
    }
    private void ManageImages(object sender,RoutedEventArgs e)=>shell?.OpenRemoteImages();
    private async void SelectImage(object sender,SelectionChangedEventArgs e)
    {
        if(replacingImages||working||active||shell is null||Images.SelectedItem is not ServerImage image)return;
        ClearLaunchFailure();
        var owner=shell;var projectOwner=documents;var connectionOwner=workspace;
        working=true;UpdateButtons();Status.Text="Проверка совместимости образа…";
        try{await owner.SelectRemoteImageAsync(image,workspace?.Connection??default,persist:false);oneRunImage=image;Status.Text="Образ проверен и выбран для следующего запуска.";}
        catch(OperationCanceledException){}
        catch(Exception error) when(Expected(error)){Status.Text=error.Message; Status.Visibility=Visibility.Visible;}
        finally
        {
            if(ReferenceEquals(shell,owner)&&ReferenceEquals(documents,projectOwner)&&workspace?.Ssh==connectionOwner?.Ssh)
            {
            var saved=owner.RemoteWorkspace is {} current && documents is {} project?ServerRunImages.Direct(current.Profile,LocalProjectKey.From(project)):null;
            if(oneRunImage==image||saved?.Reference==image.Reference&&saved.Id==image.Id)confirmedImage=image;
            replacingImages=true;
            try{Images.SelectedItem=confirmedImage;}finally{replacingImages=false;}
            UpdateImageSummary();working=false;SelectionInputsChanged(this, EventArgs.Empty);UpdateButtons();await ObserveAsync(true);
            }
            else working=false;
        }
    }
    private async Task ObserveAsync(bool loadImages)
    {
        if(working || observing || !IsVisible || shell?.RemoteWorkspace is not { } connected || shell.Documents is not { } project || shell.EnvironmentSettings is not { } environment) return;
        observing=true;
        using var request = CancellationTokenSource.CreateLinkedTokenSource(connected.Connection);
        observationRequest = request;
        var version=generation;
        try
        {
            if(workspace?.Ssh!=connected.Ssh || workspace?.Profile.Id!=connected.Profile.Id || workspace?.Connection!=connected.Connection || !ReferenceEquals(documents,project))
            {
                Reset(); workspace=connected; documents=project;
                documents.Changed += SelectionInputsChanged;
                client=new(connected.Ssh,connected.Profile,Path.GetFullPath(project.Project.RepositoryPath));
                snapshot=new(connected.Ssh);
                choices=new(project,environment); choices.PropertyChanged+=ChoicesChanged; Choices.DataContext=choices;
                display=new(project,environment); display.ClearRemoteRun();
                var known=InheritedEnvironment();
                foreach(var entry in environment.Current.Entries)
                    if(environment.ReadValue(entry.Name) is { } value) known[entry.Name]=value;
                secrets=SensitiveValuesCollector.Collect(project,environment,known);
                display.RemoteArtifactLoader=(run,artifact,ct)=>snapshot.DownloadFolderAsync(run,artifact,ct);
                display.RemoteDetailLoader = snapshot.DownloadDetailAsync;
                display.RemoteRefreshRequested=()=>ObserveAsync(false);
                RunHost.Content=new RunView {DataContext=display};
                loadImages=true;
            }
            workspace=connected;
            client=new(connected.Ssh,connected.Profile,Path.GetFullPath(project.Project.RepositoryPath));
            version=generation;
            if(!HistoryMode && (loadImages||forceImageRefresh))
            {
                var profile=connected.Profile;
                var images=await new ServerRegistry(connected.Ssh,profile.Registry,profile.WorkingImage,profile.DockerConfigPath).ListImagesAsync(request.Token);
                if(!Current(connected,project,version)) return;
                var preferred=oneRunImage?.Reference??ServerRunImages.Get(profile,LocalProjectKey.From(project));
                var stored=oneRunImage is {} temporary?new ServerRunImage(temporary.Reference,temporary.Id):ServerRunImages.Direct(profile,LocalProjectKey.From(project));
                var available=images.Where(image=>ImageEligible(profile,project,image) &&
                    (!image.IsCiImage || ProjectImages.Matches(image,project.Project.Name,new[]{preferred}))).ToArray();
                replacingImages=true;
                try
                {
                    Images.ItemsSource=available;
                    Images.SelectedItem=available.FirstOrDefault(image=>image.Reference==preferred && (stored is null||image.Id==stored.Id));
                }
                finally{replacingImages=false;}
                confirmedImage=Images.SelectedItem as ServerImage;forceImageRefresh=false;
                UpdateImageSummary();
            }
            var rows=await client!.ListAsync(request.Token);
            if(!Current(connected,project,version)) return;
            if(!HistoryMode && shell!.TakeRemoteResult(true) is {} requested)
            {
                PartialPipeline.IsChecked = false;
                showingRunResult = true;
                ClearStageCatalog();
                selected=rows.FirstOrDefault(item=>item.Id==requested);
                if(selected is null){display?.ClearRemoteRun();SetObservedStatus("Выбранный запуск недоступен. Откройте другой запуск из истории.");return;}
            }
            selected=rows.FirstOrDefault(item=>item.Id==selected?.Id) ?? rows.FirstOrDefault();
            replacingRows=true;
            if(HistoryMode) { historyRows=rows; ApplyHistoryFilter(); }
            History.SelectedItem=selected;
            OpenHistoryResult.IsEnabled=HistoryMode&&selected is not null;
            replacingRows=false;
            if(HistoryMode)
            {
                Status.Visibility=rows.Count==0?Visibility.Visible:Visibility.Collapsed;
                SetObservedStatus(rows.Count==0?"Прямых SSH запусков пока нет.":$"Запусков: {rows.Count} · обновлено {DateTime.Now:HH:mm:ss}");
                return;
            }
            if(selected is null)
            {
                active=false; display?.ClearRemoteRun();
                SetObservedStatus("Выберите профиль, pipeline и образ на сервере.");
                return;
            }
            await ReadAsync(connected,project,version,request.Token);
        }
        catch(OperationCanceledException) { }
        catch(Exception error) when(Expected(error)) { if(Current(connected,project,version)) { display?.RemoteStateUnavailable(); SetObservedStatus(error.Message); Status.Visibility=Visibility.Visible; } }
        finally
        {
            observationRequest=null; observing=false; UpdateButtons();
            if (Current(connected, project, version) && EditingStages && stageSelection is null &&
                catalogRequest is null && catalogError is null)
                RefreshStageCatalog();
            if(IsLoaded && IsVisible && shell?.RemoteWorkspace is { } current && !current.Connection.IsCancellationRequested &&
                shell.Documents is not null && (request.IsCancellationRequested || !ReferenceEquals(workspace,current) || !ReferenceEquals(documents,shell.Documents)))
                _=Dispatcher.BeginInvoke(new Action(async()=>await ObserveAsync(true)));
        }
    }

    internal static IReadOnlyList<ServerImage> EligibleImages(IReadOnlyList<ServerImage> images,string? workingImage)=>
        images.Where(item=>item.IsCiImage || item.Reference==workingImage || item.Digests.Contains(workingImage??"",StringComparer.Ordinal)).ToArray();
    internal static ServerImage? DefaultImage(IReadOnlyList<ServerImage> images,string? workingImage)=>
        images.FirstOrDefault(item=>item.Reference==workingImage || item.Digests.Contains(workingImage??"",StringComparer.Ordinal)) ;

    private async Task ReadAsync(RemoteWorkspace connected,DocumentSet project,long version,CancellationToken ct)
    {
        var submission=selected!;
        var observation=await client!.ReadAsync(submission,ct);
        if(!Current(connected,project,version) || selected?.Id!=submission.Id) return;
        UpdateRunActivity(observation.Active);
        UpdateImageSummary();
        if(observation.Run is { } run)
        {
            var local=await snapshot!.RefreshAsync(run,display!.RunLog.SelectedStageId,ct);
            if(!Current(connected,project,version) || selected?.Id!=submission.Id) return;
            await display.ObserveRemoteAsync(local,submission.BranchDisplay,secrets,ct,snapshot.LogsReset,
                submission.Branch is { Length: > 0 } branch ? $"Источник: рабочая копия из ветки {branch}" : "Источник: рабочая копия");
            if(!Current(connected,project,version) || selected?.Id!=submission.Id) return;
        }
        else display!.ClearRemoteRun(true);
        var console=observation.Console;
        foreach(var secret in secrets.Where(value=>value.Length>0)) console=console.Replace(secret,"[скрыто]",StringComparison.Ordinal);
        display!.SetRemoteConsole(console,$"SSH · {connected.Profile.Username}@{connected.Profile.Host}:{connected.Profile.Port}");
        SetObservedStatus($"{submission.Pipeline} · {submission.Profile}"+
            $" · {(active?"Выполняется":observation.ExitCode is { } code?$"Код завершения: {code}":"Ожидаем состояние запуска")} · обновлено {DateTime.Now:HH:mm:ss}");
    }

    private async void Launch(object sender,RoutedEventArgs e)
    {
        if(!ConfirmedImageCurrent() || !StartButton.IsEnabled || working || workspace is not { } connected || documents is not { } project || choices is null || Images.SelectedItem is not ServerImage image || shell?.EnvironmentSettings is not { } environment) return;
        ClearLaunchFailure();
        if(project.IsDirty || project.HasUnresolvedWrites) { ShowLaunchFailure("Сначала сохраните изменения проекта кнопкой «Сохранить», затем повторите запуск по SSH."); return; }
        var pipeline=choices.SelectedPipeline!;
        var profile=choices.SelectedProfile?.Name ?? project.ReadYamlScalar(project.ConfigurationPath,["default_profile"]) ?? "";
        var stageIds = RequestedStageIds;
        var expectedHash = stageIds is not null ? catalogInputs?.ConfigurationHash : null;
        if (PartialRunEnabled && (stageIds is not { Count: > 0 } || expectedHash is null)) return;
        var catalogSelection = stageSelection;
        var stageKinds = stageIds is null ? null : catalogSelection?.Catalog.Stages
            .Where(stage => stageIds.Contains(stage.Id)).Select(stage => stage.Kind ?? stage.Id).Distinct().ToArray();
        var version=++generation;
        working=true; UpdateButtons();
        UpdateLaunchProgress(new("Подготовка SSH-запуска…",0,0),TimeSpan.Zero);
        var transferClock=new Stopwatch();
        var progress=new Progress<RemoteImageTransferProgress>(value=>
        {
            if(!working || !Current(connected,project,version)) return;
            if(value.TotalBytes>0 && !transferClock.IsRunning) transferClock.Start();
            UpdateLaunchProgress(value,transferClock.Elapsed);
        });
        var repairCancelled = false;
        var submitted = false;
        try
        {
            var inherited=InheritedEnvironment();
            var values=await environment.CreateSnapshotAsync(inherited, stageKinds, includeAllureProjectIdFallback: false);
            if(!Current(connected,project,version) || project.IsDirty || project.HasUnresolvedWrites) return;
            secrets=SensitiveValuesCollector.Collect(project,environment,values);
            if (stageIds is not null && !ReferenceEquals(catalogSelection, stageSelection))
            {
                catalogError = "Параметры изменились. Проверьте выбор этапов и повторите запуск.";
                return;
            }
            var submission=await client!.StartAsync(new(project.Project.RepositoryPath,project.ConfigurationPath,pipeline,profile,stageIds,values,image.Reference)
                { ExpectedImageId=image.Id, ProjectKey=LocalProjectKey.From(project), ExpectedConfigurationHash=expectedHash,
                  ResolveAllureProjectIdFallback = () => environment.ResolveAllureProjectIdFallback(values) },
                connected.Connection,progress,ensureAutoCleanup:true,
                confirmSharedLockRepair:(plan,ct)=>ConfirmSharedLockRepairAsync(
                    connected,project,version,plan,ct,()=>repairCancelled=true));
            submitted = true;
            if(!Current(connected,project,version)) return;
            selected=submission; active=true;showingRunResult=false; submittedImage=image;oneRunImage=null;forceImageRefresh=true;
            display!.ClearRemoteRun();
            await ReadAsync(connected,project,version,connected.Connection);
        }
        catch(OperationCanceledException) when (repairCancelled && Current(connected,project,version))
        {
            ShowLaunchFailure("Настройка общих блокировок отменена; сервер не изменён.");
        }
        catch(OperationCanceledException) { }
        catch(DirectStageSelectionException error) when (Current(connected, project, version))
        {
            if (error.ConfigurationChanged) ClearStageCatalog();
            catalogError = error.Message;
        }
        catch(Exception error) when(Expected(error))
        {
            if(Current(connected,project,version))
            {
                if (submitted) SetObservedStatus(error.Message);
                else ShowLaunchFailure(error.Message);
            }
        }
        finally { working=false; ProjectTransferBar.Visibility=Visibility.Collapsed; UpdateButtons(); }
    }

    internal async Task<SharedLockRepairApproval> ConfirmSharedLockRepairAsync(
        RemoteWorkspace connected,
        DocumentSet project,
        long version,
        SharedLockRepairPlan plan,
        CancellationToken ct,
        Action? onCancelled = null,
        Func<SharedLockRepairPlan, CancellationToken, Task<SharedLockRepairApproval>>? promptOverride = null)
    {
        var approval = await SharedLockRepairDialog.ConfirmWithStalenessGuardAsync(
            plan,
            () => Current(connected, project, version),
            promptOverride ?? ((repairPlan, token) => ShowSharedLockRepairDialogAsync(connected.Profile, repairPlan, token)),
            ct);
        if (!approval.Approved)
            onCancelled?.Invoke();
        return approval;
    }

    private Task<SharedLockRepairApproval> ShowSharedLockRepairDialogAsync(
        ServerProfile profile,
        SharedLockRepairPlan repairPlan,
        CancellationToken ct)
    {
        if (ct.IsCancellationRequested)
            return Task.FromResult(new SharedLockRepairApproval(Approved: false, SelectedGroupName: null));

        if (Dispatcher.CheckAccess())
        {
            var dialog = new SharedLockRepairDialog(profile, repairPlan);
            return Task.FromResult(dialog.ShowForApproval(Window.GetWindow(this), ct));
        }

        return Dispatcher.InvokeAsync(() =>
        {
            var dialog = new SharedLockRepairDialog(profile, repairPlan);
            return dialog.ShowForApproval(Window.GetWindow(this), ct);
        }).Task;
    }
    internal void UpdateLaunchProgress(RemoteImageTransferProgress value,TimeSpan elapsed)
    {
        ProjectTransferBar.Visibility=Visibility.Visible;
        ProjectTransferBar.IsIndeterminate=value.TotalBytes<=0;
        Status.Visibility=Visibility.Visible;
        if(value.TotalBytes<=0) { Status.Text=value.FileName; return; }
        var copied=Math.Clamp(value.BytesRead,0,value.TotalBytes);
        ProjectTransferBar.Value=100d*copied/value.TotalBytes;
        var speed=elapsed.TotalSeconds>0?copied/elapsed.TotalSeconds/1_000_000:0;
        Status.Text=$"Передача проекта: {copied/1_000_000m:N1} / {value.TotalBytes/1_000_000m:N1} МБ · осталось {(value.TotalBytes-copied)/1_000_000m:N1} МБ · {speed:N1} МБ/с";
    }
    private async void Cancel(object sender,RoutedEventArgs e)
    {
        if(working || !active || selected is null || client is null || workspace is not { } connected || documents is not { } project) return;
        var version=++generation;
        working=true; UpdateButtons();
        try { await client.CancelAsync(selected,connected.Connection); if(Current(connected,project,version)) SetObservedStatus("Запрос отмены передан на SSH-сервер."); }
        catch(OperationCanceledException) { }
        catch(Exception error) when(Expected(error)) { if(Current(connected,project,version)) { SetObservedStatus(error.Message); Status.Visibility=Visibility.Visible; } }
        finally { working=false; UpdateButtons(); }
        await ObserveAsync(false);
    }
    private async void Refresh(object sender,RoutedEventArgs e)=>await ObserveAsync(true);
    private async void SelectRun(object sender,SelectionChangedEventArgs e)
    {
        OpenHistoryResult.IsEnabled=HistoryMode&&History.SelectedItem is DirectRunSubmission;
        if(working || replacingRows || History.SelectedItem is not DirectRunSubmission submission) return;
        if(HistoryMode){selected=submission; HistoryDetails.Visibility=Visibility.Visible; return;}
        selected=submission; display?.ClearRemoteRun(); await ObserveAsync(false);
    }
    internal void OpenSelectedHistoryResult()
    {
        if(HistoryMode && !working && History.SelectedItem is DirectRunSubmission submission && workspace is {} connected)
            shell?.OpenRemoteResults(connected,submission.Id,true);
    }
    private void OpenHistoryResultClick(object sender,RoutedEventArgs e)=>OpenSelectedHistoryResult();
    private void OpenHistoryResultDoubleClick(object sender,System.Windows.Input.MouseButtonEventArgs e)
    { if(ItemsControl.ContainerFromElement(History,e.OriginalSource as DependencyObject) is ListBoxItem)OpenSelectedHistoryResult(); }
    private void OpenHistoryResultKey(object sender,System.Windows.Input.KeyEventArgs e)
    { if(e.Key==System.Windows.Input.Key.Enter && HistoryMode){OpenSelectedHistoryResult();e.Handled=true;} }
    private static bool Expected(Exception error)=>error is IOException or InvalidOperationException or ArgumentException or TimeoutException or UnauthorizedAccessException or System.Text.Json.JsonException or Renci.SshNet.Common.SshException;
    private static Dictionary<string,string> InheritedEnvironment()=>Environment.GetEnvironmentVariables().Cast<System.Collections.DictionaryEntry>()
        .ToDictionary(item=>(string)item.Key,item=>(string)item.Value!,StringComparer.OrdinalIgnoreCase);
}
