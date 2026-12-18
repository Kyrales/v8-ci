using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class RemoteRunsView
{
    private IReadOnlyList<CiPipeline> historyRows=[];
    private long historySelectionVersion;
    private CancellationTokenSource? historyDetailsCancellation;
    private void CancelProviderHistoryDetails()
    {
        ++historySelectionVersion;
        historyDetailsCancellation?.Cancel();
        historyDetailsCancellation=null;
    }
    private void FilterProviderHistory(object sender,RoutedEventArgs e)
    {
        if(ProviderHistorySearch is null||ProviderHistoryStatus is null||ProviderHistory is null)return;
        var previousId=(ProviderHistory.SelectedItem as CiPipeline)?.Id;
        ApplyProviderHistoryFilter();
        if(ProviderHistory.SelectedItem is CiPipeline selected&&selected.Id!=previousId&&workspace is {} connected)_=ReadProviderHistoryDetailsAsync(connected,selected);
    }
    private void ApplyProviderHistoryFilter()
    {
        var selectedId=(ProviderHistory.SelectedItem as CiPipeline)?.Id??focusedPipeline;
        var query=ProviderHistorySearch.Text.Trim();var status=ProviderHistoryStatus.SelectedItem as string??"Все";
        var rows=historyRows.Where(row=>(status=="Все"||row.StatusLabel==status)&&(query.Length==0||
            new[]{row.Id,row.LocalId,row.Ref,row.Commit}.Any(value=>value?.Contains(query,StringComparison.OrdinalIgnoreCase)==true))).ToArray();
        var previous=replacingRows;replacingRows=true;
        try
        {
            ProviderHistory.ItemsSource=rows;
            ProviderHistory.SelectedItem=rows.FirstOrDefault(row=>row.Id==selectedId)??rows.FirstOrDefault();
        }
        finally {replacingRows=previous;}
        focusedPipeline=(ProviderHistory.SelectedItem as CiPipeline)?.Id;
        if(focusedPipeline!=selectedId)CancelProviderHistoryDetails();
        ProviderHistoryDetails.Visibility=focusedPipeline is null?Visibility.Collapsed:Visibility.Visible;
        OpenHistoryResult.IsEnabled=focusedPipeline is not null;
        if(ProviderHistory.SelectedItem is CiPipeline selected)
        {
            var previousDetails=ProviderHistoryDetails.DataContext as ProviderHistoryEntry;
            ProviderHistoryDetails.DataContext=previousDetails is not null && previousDetails.Pipeline.Id==selected.Id
                ?previousDetails with { Pipeline=selected }:new ProviderHistoryEntry(selected);
        }
        else {ProviderHistoryDetails.DataContext=null;}
    }
    private async void SelectProviderHistory(object sender,SelectionChangedEventArgs e)
    {
        if(replacingRows)return;
        CancelProviderHistoryDetails();
        OpenHistoryResult.IsEnabled=ProviderHistory.SelectedItem is CiPipeline;
        if(ProviderHistory.SelectedItem is not CiPipeline pipeline){focusedPipeline=null;ProviderHistoryDetails.DataContext=null;ProviderHistoryDetails.Visibility=Visibility.Collapsed;return;}
        focusedPipeline=pipeline.Id;
        ProviderHistoryDetails.Visibility=Visibility.Visible;
        ProviderHistoryDetails.DataContext=new ProviderHistoryEntry(pipeline);
        if(workspace is {} connected)await ReadProviderHistoryDetailsAsync(connected,pipeline);
    }
    private async Task ReadProviderHistoryDetailsAsync(RemoteWorkspace connected,CiPipeline pipeline,IReadOnlyList<RemoteRun>? prefetched=null)
    {
        // Keep an in-flight read across provider polls of the same selection.
        if(historyDetailsCancellation is not null&&prefetched is null)return;
        CancelProviderHistoryDetails();
        var version=historySelectionVersion;
        using var cancellation=CancellationTokenSource.CreateLinkedTokenSource(connected.Connection);
        historyDetailsCancellation=cancellation;
        try
        {
            var runs=(prefetched??(source is not null?await source.ListAsync(pipeline.Id,cancellation.Token):[]))
                .Where(run=>run.PipelineId==pipeline.Id).OrderByDescending(run=>run.StartedAt).ToArray();
            var run=runs.FirstOrDefault();
            var reportFailure=project is { Provider:CiProvider.GitLab } gitLab && token is { } credential &&
                pipeline.ProjectId==gitLab.ProjectId &&
                (run is null || GitLabReportFailure.MatchesLatestRun(run,runs) && GitLabReportFailure.CanSupplement(run))
                ?await ReadHistoryReportFailureAsync(gitLab,credential,pipeline,cancellation.Token):null;
            if(!Current(connected)||version!=historySelectionVersion||ProviderHistory.SelectedItem is not CiPipeline selected||selected.Id!=pipeline.Id)return;
            ProviderHistoryDetails.DataContext=new ProviderHistoryEntry(selected,run,reportFailure);
        }
        catch(OperationCanceledException){}
        catch(Exception error)when(Expected(error))
        {
            if(Current(connected)&&version==historySelectionVersion)Status.Text="Состояние v8-ci недоступно: "+error.Message;
        }
        finally {if(ReferenceEquals(historyDetailsCancellation,cancellation))historyDetailsCancellation=null;}
    }

    private async Task<string?> ReadHistoryReportFailureAsync(CiProjectLink gitLab,string credential,CiPipeline pipeline,CancellationToken ct)
    {
        try
        {
            var attempts=await client.ListJobsAsync(gitLab,credential,pipeline,ct,includeRetried:true);
            return GitLabReportFailure.FirstFailedReportJob(attempts) is { } report
                ?await ReadGitLabReportFailureAsync(gitLab,credential,report,ct):null;
        }
        catch(Exception error) when(Expected(error) || error is OperationCanceledException && !ct.IsCancellationRequested)
        { return null; }
    }

    private async Task<string> ReadGitLabReportFailureAsync(CiProjectLink gitLab,string credential,CiJob job,CancellationToken ct)
    {
        string? trace;
        try { trace=await client.GetJobLogAsync(gitLab,credential,job,ct); }
        catch(Exception error) when(Expected(error) || error is OperationCanceledException && !ct.IsCancellationRequested)
        { trace=null; }
        return GitLabReportFailure.Describe(trace,credential);
    }
    private void CopyProviderId(object sender,RoutedEventArgs e)
    {
        if(ProviderHistoryDetails.DataContext is ProviderHistoryEntry entry)Clipboard.SetText(entry.RunIdLabel);
    }
    private void CopyProviderDetail(object sender,RoutedEventArgs e)
    {
        if(sender is Button {Tag:string text}&&text.Length>0&&text is not ("Не зафиксирован" or "Нет сохранённого состояния v8-ci"))Clipboard.SetText(text);
    }
}
