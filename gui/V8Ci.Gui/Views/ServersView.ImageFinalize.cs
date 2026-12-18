using System.IO;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    internal static Task<FileStream> AcquireServerTagLeaseAsync(ServerProfile profile,string reference,CancellationToken ct)
        =>AcquireServerImageLeaseAsync(profile,Docker.DockerResourceIdentity.NormalizeReference(reference),ct);

    private static Task<FileStream> AcquireServerInputLeaseAsync(ServerProfile profile,CancellationToken ct)
        =>AcquireServerImageLeaseAsync(profile,null,ct);

    private static async Task<FileStream> AcquireServerImageLeaseAsync(ServerProfile profile,string? reference,CancellationToken ct)
    {
        var directory=Storage.UserStorage.PathFor("service/image-replacements");
        Directory.CreateDirectory(directory);
        var identity=System.Text.Json.JsonSerializer.Serialize(new object?[]{profile.Host.ToUpperInvariant(),profile.Port,
            reference is null?null:profile.DockerConfigPath,reference});
        var name=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(identity)));
        while(true)
        {
            ct.ThrowIfCancellationRequested();
            try{return new FileStream(Path.Combine(directory,name+".lock"),FileMode.OpenOrCreate,FileAccess.ReadWrite,FileShare.None,1,FileOptions.DeleteOnClose);}
            catch(IOException error)when((error.HResult&0xffff) is 32 or 33){await Task.Delay(200,ct);}
        }
    }
    internal static bool SameImageTag(string? first,string second)=>first is not null &&
        Docker.DockerResourceIdentity.Key("server",first)==Docker.DockerResourceIdentity.Key("server",second);
    internal static bool IsGitLabWorkingTag(ServerProfile profile,string reference)=>
        profile.CiProvider=="GitLab"&&SameImageTag(profile.WorkingImage,reference);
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
        // Keep remote verification and local selection persistence ordered across GUI instances and both build modes.
        await using var tagLease=await AcquireServerTagLeaseAsync(profile,plan.Reference,ct);
        profile=update(current=>current);
        finalizer=new ServerImageBuild(transport,profile);
        var observed=await finalizer.GetStatusAsync(before.OperationId,ct);
        if(observed is not {Verified:true}||observed.ImageId!=before.ImageId)
            throw new IOException("Образ изменился после проверки. Обновите состояние операции.");
        before=observed;
        var result=before;
        var replacement=profile.PendingImageChange;
        if(replacement is not null&&(replacement.NextReference!=plan.Reference||replacement.NextId!=before.ImageId))
            throw new IOException("Незавершённая замена относится к другому образу.");
        void Save(Func<ServerProfile,ServerProfile> change)=>profile=update(change);
        async Task Finalize(CancellationToken token)
        {
            Save(current=>current);
            ServerProjectProfiles.RequireUnsharedBuildTarget(profile,plan.Reference);
            var workingTag=IsGitLabWorkingTag(profile,plan.Reference);
            if(composition.PublishWorkingTag&&!workingTag)
                throw new IOException("Рабочий тег GitLab изменился. Проверьте состав повторно.");
            if(workingTag&&!plan.RequiresPush)
                throw new IOException("Для замены рабочего тега GitLab нужна публикация в registry. Вернитесь к составу образа и подтвердите операцию заново.");
            if(composition.PublishWorkingTag)
                await RequirePublicationConnectionAsync(composition,profile,transport,null,token);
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
                Save(current=>current with{RollbackImage=null,RollbackImageId=null,RollbackImageDigest=null});
            Save(current=>current with{PendingImageChange=null});
        }
        else if(result.Verified&&result.Reference==plan.Reference&&SameImageTag(profile.RollbackImage,plan.Reference))
            Save(current=>current with{RollbackImage=null,RollbackImageId=null,RollbackImageDigest=null});
        if(result.Reference!=plan.Reference)result=result with{Status="failed",Stage="publish",Verified=false};
        if(composition.PublishWorkingTag&&result.Verified&&result.Reference==plan.Reference)
        {
            if(result.Digest is not { Length: >0 } digest)
                throw new IOException("Публикация рабочего тега не подтверждена.");
            result=result with{Publication=new(RegistryPublicationStatus.Published,digest)};
        }
        if(result.Verified&&result.Reference==plan.Reference)
            Save(current=>ServerRunImages.WithVerifiedReplacement(current,result,plan.Reference));
        return(profile,result);
    }
}
