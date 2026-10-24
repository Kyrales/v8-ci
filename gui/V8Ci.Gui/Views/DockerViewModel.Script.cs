using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Views;

public sealed partial class DockerViewModel
{
    private bool scriptTrusted;
    public string? ScriptReviewHash {get;private set;}
    public string ScriptPreview {get;private set;}="";
    public bool CanTrustScript=>InputsEditable && ScriptReviewHash is not null;
    public bool ScriptTrusted {get=>scriptTrusted;set {if(!InputsEditable || value && ScriptReviewHash is null)return;scriptTrusted=value;Changed();Changed(nameof(CanBuild));Changed(nameof(BuildUnavailableReason));}}
    private void ResetScriptReview()
    {
        scriptTrusted=false;ScriptReviewHash=null;ScriptPreview="";
        Changed(nameof(ScriptTrusted));Changed(nameof(ScriptReviewHash));Changed(nameof(ScriptPreview));Changed(nameof(CanTrustScript));
    }
    public async Task ReviewScriptAsync(CancellationToken ct)
    {
        if(!InputsEditable || !IsLegacyScript)return;
        var source=documents;var build=Build.Snapshot(context,"script");
        busy=true;Error=null;ResetScriptReview();StateChanged();
        try
        {
            var review=await new ScriptAdapter().ReviewAsync(source.Project,build.ScriptPath,ct);
            if(!ReferenceEquals(source,documents))return;
            var values=environment.Current.Entries.ToDictionary(entry=>entry.Name,entry=>environment.ReadValue(entry.Name)??"",StringComparer.OrdinalIgnoreCase);
            var secrets=SensitiveValuesCollector.Collect(documents,environment,values).ToList();
            if(buildEnvironment is { } parameters)
                secrets.AddRange(parameters.Current.Entries.Where(entry=>entry.Kind==EnvValueKind.SecretReference).Select(entry=>parameters.ReadValue(entry.Name)??""));
            if(build.BuildEnvironmentPath.Length!=0)
            {
                var env=await new ScriptAdapter().ReviewAsync(source.Project,build.BuildEnvironmentPath,ct);
                var parsed=EnvDocument.Parse(env.Text);
                if(IsCustomScript)secrets.AddRange(parsed.Entries.Select(entry=>parsed[entry.Name]??""));
                foreach(var name in new[]{"ServerUser1C","ServerPassword1C","ONEC_USERNAME","ONEC_PASSWORD","DOCKER_LOGIN","DOCKER_PASSWORD"})
                    if(parsed[name] is {Length:>0} secret)secrets.Add(secret);
            }
            if(!ReferenceEquals(source,documents))return;
            var preview=review.Text;
            foreach(var secret in secrets.SelectMany(value=>new[]{value}.Concat(value.Split(['\r','\n'],StringSplitOptions.RemoveEmptyEntries))).Where(value=>value.Length!=0).Distinct(StringComparer.Ordinal).OrderByDescending(value=>value.Length))
                preview=preview.Replace(secret,"[скрыто]",StringComparison.Ordinal);
            ScriptReviewHash=review.Hash;ScriptPreview=preview;Status="Скрипт прочитан";
            Changed(nameof(ScriptReviewHash));Changed(nameof(ScriptPreview));
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or JsonException)
        {Error="Не удалось прочитать скрипт или параметры сборки.";}
        finally{busy=false;Changed(nameof(CanTrustScript));StateChanged();}
    }
    private async Task<bool> RunLegacyScriptAsync(OperationSnapshot owner,DockerBuildSettings build,CancellationToken ct)
    {
        if(!scriptTrusted || ScriptReviewHash is null)throw new InvalidOperationException("Просмотрите скрипт и подтвердите доверие.");
        using var preparation=IsCustomScript ? await new ScriptAdapter().PrepareCustomAsync(owner.Project,build.ScriptPath,build with{ScriptTrustHash=ScriptReviewHash},ct) :
            await new ScriptAdapter().PrepareAsync(owner.Project,build.ScriptPath,build with{ScriptTrustHash=ScriptReviewHash},ct);
        operation??=new(owner.Executable,registry,probeEnvironment);operation.Changed-=StateChanged;operation.Changed+=StateChanged;
        operation.Output-=Append;operation.Output+=Append;ClearOperationLog();Status="Выполнение внешнего скрипта";StateChanged();
        var result=await operation.RunLegacyAsync(owner,build.Context,preparation,ct);
        Status=result.ExitCode==0 ? "Скрипт завершён · образ не подтверждён" : "Результат скрипта неизвестен · проверьте Docker";
        return false;
    }
}
