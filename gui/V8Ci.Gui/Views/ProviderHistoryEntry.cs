using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed record ProviderHistoryEntry(CiPipeline Pipeline,RemoteRun? Run=null,string? ReportFailure=null)
{
    public string PipelineLabel=>"#"+Pipeline.LocalId;
    public string RunIdLabel=>Run?.Id??Pipeline.Id;
    public string GitBranchLabel=>Pipeline.Ref;
    public string CommitLabel=>Pipeline.Commit??"Не зафиксирован";
    public string StatusLabel=>Pipeline.StatusLabel;
    public string StartedLabel=>Run?.StartedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss")??Pipeline.StartedLabel;
    private JsonElement? State
    {
        get { if(Run is null || Run.StateJson.Length==0)return null; using var doc=JsonDocument.Parse(Run.StateJson);return doc.RootElement.Clone(); }
    }
    private string? Text(string name)=>State is {} state && state.TryGetProperty(name,out var value)&&value.ValueKind==JsonValueKind.String?value.GetString():null;
    public string ProfileLabel=>Text("profile")??"Не зафиксирован";
    public string ImageLabel
    {
        get
        {
            if(State is not {} state)return "Не зафиксирован";
            if(state.TryGetProperty("execution_image",out var image)&&image.ValueKind==JsonValueKind.String)return image.GetString()??"Не зафиксирован";
            return state.TryGetProperty("docker_identity",out var identity)&&identity.ValueKind==JsonValueKind.Object&&identity.TryGetProperty("image_id",out var id)?id.GetString()??"Не зафиксирован":"Не зафиксирован";
        }
    }
    public string DurationLabel=>State is {} state&&state.TryGetProperty("duration_ms",out var value)&&value.ValueKind==JsonValueKind.Number&&value.TryGetInt64(out var ms)&&ms>=0&&ms<=315537897599999
        ?TimeSpan.FromMilliseconds(ms).ToString(@"hh\:mm\:ss"):Pipeline.DurationLabel;
    public string ArtifactsSizeLabel
    {
        get
        {
            if(State is not {} state||!state.TryGetProperty("artifacts",out var artifacts)||artifacts.ValueKind!=JsonValueKind.Object)return "Нет данных";
            decimal bytes=0;foreach(var item in artifacts.EnumerateObject())
                if(item.Value.ValueKind==JsonValueKind.Object&&item.Value.TryGetProperty("size",out var size)&&size.ValueKind==JsonValueKind.Number&&size.TryGetInt64(out var count)&&count>=0)bytes+=count;
            return $"{bytes/1_000_000m:N2} МБ";
        }
    }
    public string ResultsPath=>Run?.Root??"Нет сохранённого состояния v8-ci";
}
