using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using static V8Ci.Gui.Servers.ServerSsh;

namespace V8Ci.Gui.Servers;

public sealed partial class ServerImageBuild
{
    internal static string CachePruneSource=>DockerRecipeTemplate.Render("distribution-cache-prune.py",new Dictionary<string,string>(),false);

    internal string CachePruneCommand(RemoteImageInputs inputs,RemoteImageBuildPlan plan,OfflineImageBundle? system,bool after)
    {
        var keep=new Dictionary<string,string?>();
        var aliases=new Dictionary<string,string>();
        if(!after||!profile.DoNotStoreDistributions)
        {
            void Keep(RemoteImageInput? input,string path)
            {
                if(input is null)return;
                keep[path]=input.ContentSha256;
                if(input.ExistingServerPath is {} source)
                {
                    keep[source]=input.ContentSha256;
                    if(after&&source!=path)aliases[source]=path;
                }
            }
            Keep(inputs.Platform,plan.PlatformPath);Keep(inputs.Edt,plan.EdtPath??"");
            Keep(new(inputs.RunnerLocalPath??"",inputs.RunnerServerPath){ContentSha256=inputs.RunnerSha256},plan.RunnerPath);
        }
        Dictionary<string,string>? systemKeep=null;
        var revision=inputs.ServerWithoutInternet?OfflineImageBundle.InstalledSystemDescription().RecipeRevision:null;
        if(!inputs.ServerWithoutInternet||after&&profile.DoNotStoreSystemDistributions)systemKeep=[];
        else if(system is {Files.Count:>0})systemKeep=system.Files.ToDictionary(file=>root+"/inputs/software/system/"+file.RelativePath,file=>file.Sha256);
        var payload=Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new{Root=root,Keep=keep,Aliases=aliases,SystemKeep=systemKeep,SystemRevision=revision,OperationId=plan.CandidateReference.Split(':')[^1],After=after}));
        var command="python3 - "+Quote(payload)+(after?" >cache-cleanup.json.tmp":"")+" <<'V8CI_CACHE_PRUNE'\n"+CachePruneSource+"\nV8CI_CACHE_PRUNE\n";
        return "# v8-ci-distribution-cache-prune\n"+(after
            ?"if "+command+"then\nmv -f -- cache-cleanup.json.tmp cache-cleanup.json\ncat -- cache-cleanup.json\nelse\nprintf '%s\\n' 'Не удалось очистить кэш дистрибутивов, подробности выше.' >&2\nfi\n"
            :command);
    }

    private async Task<HashSet<string>> PruneDistributionCacheAsync(RemoteImageInputs inputs,RemoteImageBuildPlan plan,OfflineImageBundle? system,CancellationToken ct,IProgress<string>? progress)
    {
        await EnsureStorageLocksAsync(ct);
        var result=await ssh.RunAsync(CachePruneCommand(inputs,plan,system,false),ct,timeout:TimeSpan.FromMinutes(10));
        if(result.ExitCode!=0)throw new IOException("Не удалось удалить прежние дистрибутивы перед загрузкой: "+result.Error);
        if(!string.IsNullOrWhiteSpace(result.Output))
        {
            using var json=JsonDocument.Parse(result.Output);
            progress?.Report($"Удалены прежние дистрибутивы: {json.RootElement.GetProperty("Removed").GetArrayLength()}; освобождено {json.RootElement.GetProperty("FreedBytes").GetInt64()/(double)(1L<<30):F3} ГиБ.");
            return json.RootElement.GetProperty("Removed").EnumerateArray().Select(value=>value.GetString()!).ToHashSet(StringComparer.Ordinal);
        }
        return [];
    }

    private async Task<IReadOnlySet<string>> ReadRemovedCacheAsync(Guid operation,CancellationToken ct)
    {
        var path=(await ResolveOperationPathAsync(operation,ct))+"/cache-cleanup.json";
        var result=await ssh.RunAsync($"if test -f {Quote(path)}; then {RegularFile(path)} && head -c 4194304 -- {Quote(path)}; fi",ct);
        if(result.ExitCode!=0||string.IsNullOrWhiteSpace(result.Output))return new HashSet<string>();
        using var json=JsonDocument.Parse(result.Output);
        return json.RootElement.GetProperty("Removed").EnumerateArray().Select(value=>value.GetString()!).ToHashSet(StringComparer.Ordinal);
    }
}
