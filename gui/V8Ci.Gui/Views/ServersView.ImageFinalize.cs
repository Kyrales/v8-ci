using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    internal static bool SameImageTag(string? first,string second)=>first is not null &&
        Docker.DockerResourceIdentity.Key("server",first)==Docker.DockerResourceIdentity.Key("server",second);
    internal static async Task VerifyUnchangedWorkingImageAsync(CiProviderClient client,CiProjectLink project,string token,
        string? expected,CancellationToken ct)
    {
        string? actual=null;
        try { actual=(await client.ReadImageVariableAsync(project,token,"*",ct)).Value; }
        catch(System.Net.Http.HttpRequestException error) when(error.StatusCode==System.Net.HttpStatusCode.NotFound) { }
        if(actual!=expected)throw new IOException("Рабочий образ GitLab изменился. Обновите подключение перед продолжением.");
    }

    // Both server build and local import use the same maintenance, publication and rollback transaction.
    private async Task<(ServerProfile Profile,RemoteImageBuildState State)> FinalizeImageCandidateAsync(ServerProfile profile,
        IServerSsh transport,RemoteImageInputs composition,RemoteImageBuildState before,
        Func<Func<ServerProfile,ServerProfile>,ServerProfile> update,CancellationToken ct)
    {
        var finalizer=new ServerImageBuild(transport,profile);
        var plan=finalizer.Preview(before.OperationId,composition);
        var result=before;
        var replacement=profile.PendingImageChange;
        if(replacement is not null&&(replacement.NextReference!=plan.Reference||replacement.NextId!=before.ImageId))
            throw new IOException("Незавершённая замена относится к другому образу.");
        void Save(Func<ServerProfile,ServerProfile> change)=>profile=update(change);
        async Task Finalize(CancellationToken token)
        {
            Save(current=>current);
            ServerProjectProfiles.RequireUnsharedBuildTarget(profile,plan.Reference);
            if(profile.CiProvider=="GitLab"&&SameImageTag(profile.WorkingImage,plan.Reference)&&!plan.RequiresPush)
                throw new IOException("Рабочий тег GitLab нельзя заменить без публикации и штатного отката. Укажите другой итоговый тег.");
            if(profile.CiProvider=="GitLab")
            {
                var(project,credential)=await OpenProviderAsync(provider,profile,token);
                await VerifyUnchangedWorkingImageAsync(provider,project,credential,profile.WorkingImage,token);
            }
            finalizer=new ServerImageBuild(transport,profile);
            result=await finalizer.FinalizeAsync(before,composition,token,async previous=>
            {
                if(profile.CiProvider!="GitLab"||!SameImageTag(profile.WorkingImage,plan.Reference))return;
                if(previous.Length==0)throw new IOException("Не найден digest прежнего рабочего образа. Замена остановлена.");
                var images=await Registry(profile,transport).ListImagesAsync(token);
                var old=images.SingleOrDefault(image=>SameImageTag(image.Reference,plan.Reference))??throw new IOException("Рабочий образ отсутствует на сервере.");
                var digest=previous.Split('@',2)[1];
                if(DigestFor(old)!=digest)throw new IOException("Локальный рабочий образ отличается от registry.");
                replacement=new(plan.Reference,old.Id,digest,plan.Reference,before.ImageId!,before.Digest??"");
                Save(current=>current with{PendingImageChange=replacement});
            });
            if(result.Reference==plan.Reference&&!result.Verified)throw new IOException("Итоговый тег не прошёл проверку.");
            if(replacement is not null&&result.Reference==plan.Reference)
            {
                replacement=replacement with{NextDigest=result.Digest!};
                Save(current=>current with{PendingImageChange=replacement});
            }
        }
        if(before.Reference!=plan.Reference)
        {
            if(profile.CiProvider=="GitLab"&&plan.RequiresPush)
                await CoordinateGitLab(profile,transport,Finalize,ct,imageSwitch:true,
                    saveMaintenance:pending=>Save(current=>current with{PendingMaintenance=pending}));
            else await Finalize(ct);
        }
        if(replacement is not null)
        {
            if(result.Reference==plan.Reference)
                Save(current=>current with{RollbackImage=plan.Reference[..plan.Reference.LastIndexOf(':')]+"@"+replacement.PreviousDigest,
                    RollbackImageId=replacement.PreviousId,RollbackImageDigest=replacement.PreviousDigest});
            Save(current=>current with{PendingImageChange=null});
        }
        if(result.Reference!=plan.Reference)result=result with{Status="failed",Stage="publish",Verified=false};
        return(profile,result);
    }
}
