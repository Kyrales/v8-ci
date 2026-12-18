using System.IO;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed partial class RunViewModel
{
    public bool IsRemoteMode { get; private set; }
    private string? remoteSourceLabel;
    private string? remoteReportFailure;
    public string? StageLogUnavailableMessage { get; private set; }
    public bool HasStageLogData=>StageLogUnavailableMessage is null;
    private void SetStageLogMessage(string? message)
    {
        StageLogUnavailableMessage=message;
        Changed(nameof(StageLogUnavailableMessage));Changed(nameof(HasStageLogData));
    }
    internal void RemoteStageLogsUnavailable(bool terminal)
    {
        ClearRemoteRun(true);
        SetStageLogMessage(terminal?"Журналы этапов не найдены на сервере. Ниже доступен сохранённый журнал команды CLI.":"Журналы этапов ещё не появились на сервере. Ниже доступен журнал команды CLI.");
    }
    internal Func<Task>? RemoteRefreshRequested { get; set; }
    internal Func<RunObservation,ResultArtifact,CancellationToken,Task<string>>? RemoteArtifactLoader { get; set; }
    internal Func<RunObservation, ObservedArtifact, CancellationToken, Task>? RemoteDetailLoader { get; set; }

    internal async Task ObserveRemoteAsync(string root,string branch,IReadOnlyList<string> secrets,CancellationToken ct,bool resetLogs=false,string? sourceLabel=null,string? reportFailure=null)
    {
        SetStageLogMessage(null);
        var selected=resetLogs?RunLog.SelectedStageId:null;
        var follow=RunLog.AutoScroll;
        if (!IsRemoteMode || trackedRoot != root)
        {
            ClearDisplayedRun();
            IsRemoteMode = true;
            IsHistoryMode = false;
            RunParametersExpanded = false;
            trackedRoot = root;
            trackedRunId = Path.GetFileName(root);
            operationSecrets = secrets.Where(value=>value.Length>0).ToArray();
            RunLog = new(operationSecrets);
            Changed(nameof(IsRemoteMode)); Changed(nameof(RunLog)); Changed(nameof(IsHistoryMode));
        }
        else if(resetLogs) { RunLog=new(operationSecrets); Changed(nameof(RunLog)); }
        resultBranch = branch;
        remoteSourceLabel = sourceLabel;
        remoteReportFailure = reportFailure;
        await RefreshRunAsync(ct);
        if(resetLogs) { RunLog.SelectedStageId=selected; RunLog.AutoScroll=follow; }
        await RunLog.ReadNextPageAsync(ct);
    }

    internal void ClearRemoteRun(bool keepConsole=false)
    {
        remoteSourceLabel = null;
        SetStageLogMessage(null);
        ClearDisplayedRun();
        IsRemoteMode = true;
        Changed(nameof(IsRemoteMode));
        if(!keepConsole) Log.Clear();
    }

    internal void RemoteStateUnavailable()
    {
        if(CurrentRun is { } run) CurrentRun=run with {IsStale=true};
        TrackingChanged();
    }

    internal void SetRemoteConsole(string text,string source)
    {
        text=System.Text.RegularExpressions.Regex.Replace(text,@"\x1B\[[0-?]*[ -/]*[@-~]","");
        var lines = text.Replace("\r\n","\n",StringComparison.Ordinal).Replace('\r','\n').Split('\n').TakeLast(4000).Select(MaskResult).ToArray();
        var prior = Log.Select(item=>item.Text).ToArray();
        if (prior.SequenceEqual(lines) && Log.FirstOrDefault()?.Source == source) return;
        var append=Log.FirstOrDefault()?.Source==source && prior.Length<=lines.Length && prior.SequenceEqual(lines.Take(prior.Length));
        if(!append) Log.Clear();
        foreach(var line in lines.Skip(append?prior.Length:0)) Log.Add(new(DateTimeOffset.Now,source,line));
    }

    internal async Task<string?> GetArtifactFolderAsync(ResultArtifact artifact,CancellationToken ct)
    {
        if (IsRemoteMode && CurrentRun is { } run && RemoteArtifactLoader is { } loader)
            return await loader(run,artifact,ct);
        return GetArtifactFolder(artifact);
    }
}
