using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Docker;

public sealed class LocalImageCatalog(string executable, OperationRegistry registry, LocalImageSettingsStore store,
    IReadOnlyDictionary<string,string>? probeEnvironment = null)
{
    internal async Task SelectCheckedAsync(OperationSnapshot owner,LocalDesktopInfo desktop,LocalProjectKey key,ServerImage image,bool requiresEdt,CancellationToken ct)
    {
        var selected=await new DockerClient(executable,owner,probeEnvironment).InspectAsync(desktop.Identity.Context,image.Reference,ct);
        if(selected.Id!=image.Id)throw new IOException("Образ изменился. Обновите список.");
        await ImageCompatibility.CheckLocalAsync(executable,owner,desktop.Identity.Context,image.Id,requiresEdt,ct);
        ct.ThrowIfCancellationRequested();
        await SelectAsync(owner,desktop,key,selected,ct);
    }
    public async Task SelectAsync(OperationSnapshot owner,LocalDesktopInfo desktop,LocalProjectKey key,DockerImage selected,CancellationToken ct)
    {
        await EnsureAsync(owner,desktop,ct);
        var environment=DockerRuntime.CreateHostEnvironment(owner.Environment);
        var reservation=new OperationSnapshot(Guid.NewGuid(),owner.Project,OperationKind.DockerBuild,executable,[],owner.WorkingDirectory,environment,[],owner.SensitiveValues,
            resourceKeys:[DockerResourceIdentity.Key(desktop.Identity.Endpoint,selected.Reference),DockerResourceIdentity.Key(desktop.Identity.Endpoint,selected.Id)],
            dockerEndpoint:desktop.Identity.Endpoint,dockerContext:desktop.Identity.Context);
        await registry.ReserveAsync(reservation,ct);
        try
        {
            var current=await new DockerClient(executable,owner,probeEnvironment).InspectAsync(desktop.Identity.Context,selected.Reference,ct);
            if(current.Id!=selected.Id||current.Endpoint!=selected.Endpoint||current.ContextFingerprint!=selected.ContextFingerprint)
                throw new IOException("Образ или Docker Engine изменился. Обновите список.");
            var preferences=store.Read(key)??throw new IOException("Не найдены настройки проекта.");
            if(preferences.PendingApply is not null)throw new IOException("Применение образа ещё не завершено.");
            if(preferences.WorkingImage?.Image.Id==current.Id&&preferences.WorkingImage.Image.Reference==current.Reference)return;
            await EnsureAsync(owner,desktop,ct);
            ct.ThrowIfCancellationRequested();
            await store.SaveAsync(key,preferences with{WorkingImage=new(null,current,desktop.EngineId),PreviousImage=LocalImageApplication.RollbackImage(preferences.WorkingImage)},ct);
        }
        finally{registry.Release(reservation.Id,0);}
    }
    internal const string MetadataFormat = "{\"Id\":{{json .Id}},\"Size\":{{json .Size}},\"Created\":{{json .Created}},\"Metadata\":{{json .Metadata}},\"Labels\":{{if .Config}}{{json (index .Config \"Labels\")}}{{else}}null{{end}},\"RepoDigests\":{{json .RepoDigests}}}";
    private async Task EnsureAsync(OperationSnapshot owner, LocalDesktopInfo desktop, CancellationToken ct)
    {
        var actual = await new LocalDesktop(executable,registry,probeEnvironment).ProbeAsync(owner,ct);
        if(actual.Identity!=desktop.Identity || actual.EngineId!=desktop.EngineId)throw new IOException("Docker Desktop Engine изменился. Обновите список.");
    }
    public async Task<IReadOnlyList<ServerImage>> ListAsync(OperationSnapshot owner,LocalDesktopInfo desktop,CancellationToken ct)
    {
        await EnsureAsync(owner,desktop,ct);
        var runtime=new DockerRuntime(executable,probeEnvironment);
        var listed=await new DockerClient(executable,owner,probeEnvironment).ListImageReferencesAsync(desktop.Identity.Context,ct);
        var metadataById=new Dictionary<string,JsonElement>(StringComparer.Ordinal);
        foreach(var ids in listed.Select(image=>image.Id).Distinct(StringComparer.Ordinal).Chunk(16))
        {
            var output=await runtime.ProbeAsync(owner,["--context",desktop.Identity.Context,"image","inspect",..ids,"--format",MetadataFormat],ct);
            foreach(var line in output.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries))
            {
                using var json=JsonDocument.Parse(line);var data=json.RootElement;var id=data.GetProperty("Id").GetString();
                if(id is null || !ids.Contains(id,StringComparer.Ordinal) || !metadataById.TryAdd(id,data.Clone()))
                    throw new IOException("Docker вернул неожиданные метаданные образа. Обновите список.");
            }
            if(ids.Any(id=>!metadataById.ContainsKey(id)))throw new IOException("Docker не вернул метаданные всех образов. Обновите список.");
        }
        var result=new List<ServerImage>();
        foreach(var image in listed)
        {
            var data=metadataById[image.Id];
            if(!data.GetProperty("Size").TryGetInt64(out var size)||size<0)throw new IOException("Docker не подтвердил размер образа.");
            var labels=data.TryGetProperty("Labels",out var value)&&value.ValueKind==JsonValueKind.Object?value:default;
            var ci=labels.ValueKind==JsonValueKind.Object && (labels.TryGetProperty("onec.version",out _) || labels.TryGetProperty("v8-ci.build-operation",out _));
            var digests=data.TryGetProperty("RepoDigests",out var dig)&&dig.ValueKind==JsonValueKind.Array?dig.EnumerateArray().Select(v=>v.GetString()!).ToArray():[];
            DateTimeOffset? created=data.TryGetProperty("Created",out var creation)&&DateTimeOffset.TryParse(creation.GetString(),out var parsed)?parsed:null;
            DateTimeOffset? placed=data.TryGetProperty("Metadata",out var metadata)&&metadata.ValueKind==JsonValueKind.Object&&metadata.TryGetProperty("LastTagTime",out var time)&&DateTimeOffset.TryParse(time.GetString(),out var tagged)&&tagged>DateTimeOffset.UnixEpoch?tagged:null;
            result.Add(new(image.Reference,image.Id,digests,ci){SizeDisplay=(image with{SizeBytes=size}).SizeLabel,CreatedAt=created,PlacedAt=placed,
                ProjectName=labels.ValueKind==JsonValueKind.Object&&labels.TryGetProperty(ProjectImages.Label,out var project)&&project.ValueKind==JsonValueKind.String?project.GetString():null});
        }
        await EnsureAsync(owner,desktop,ct);return result;
    }
    public async Task RemoveAsync(OperationSnapshot owner,LocalDesktopInfo desktop,string reference,string expectedId,CancellationToken ct)
    {
        await EnsureAsync(owner,desktop,ct);
        var client=new DockerClient(executable,owner,probeEnvironment);
        var image=await client.InspectAsync(desktop.Identity.Context,reference,ct);
        if(image.Id!=expectedId)throw new IOException("Образ изменился. Обновите список.");
        void ProtectBinding()
        {
            if(store.ProtectedBindings(includeSelections: false, includeRollback: false).Any(binding=>binding.EngineId==desktop.EngineId&&binding.Image.Endpoint==desktop.Identity.Endpoint&&
                (binding.Image.Id==image.Id||binding.Image.Reference==reference)))throw new IOException("Образ используется для локального запуска или применения.");
            if(registry.Active.Any(record=>record.DockerEndpoint==desktop.Identity.Endpoint&&record.DockerImageId==image.Id))
                throw new IOException("Образ используется выполняющейся операцией.");
        }
        ProtectBinding();
        var environment=DockerRuntime.CreateHostEnvironment(owner.Environment);
        if(probeEnvironment is not null)foreach(var pair in probeEnvironment)environment[pair.Key]=pair.Value;
        var snapshot=new OperationSnapshot(Guid.NewGuid(),owner.Project,OperationKind.DockerBuild,executable,
            ["--context",desktop.Identity.Context,"image","rm",reference,"--no-prune"],owner.WorkingDirectory,environment,[],owner.SensitiveValues,
            dockerImageReference:reference,resourceKeys:[DockerResourceIdentity.Key(desktop.Identity.Endpoint,reference),DockerResourceIdentity.Key(desktop.Identity.Endpoint,image.Id)],
            dockerEndpoint:desktop.Identity.Endpoint,dockerContext:desktop.Identity.Context);
        await registry.ReserveAsync(snapshot,ct);
        CliInvocation? child=null;
        try
        {
            await EnsureAsync(owner,desktop,ct);ProtectBinding();
            if((await client.InspectAsync(desktop.Identity.Context,reference,ct)).Id!=expectedId)throw new IOException("Тег изменился перед удалением.");
            var runtime=new DockerRuntime(executable,probeEnvironment);
            var containers=await runtime.ProbeAsync(owner,["--context",desktop.Identity.Context,"ps","-aq","--no-trunc","--filter","ancestor="+image.Id],ct);
            if(!string.IsNullOrWhiteSpace(containers))throw new IOException("Образ используется контейнером Docker.");
            child=await new CliClient().StartAsync(snapshot,ct);registry.AttachProcess(snapshot.Id,child.Identity);
            await foreach(var _ in child.Output.ReadAllAsync(ct)){}
            var exit=await child.Completion;
            if(exit!=0){registry.FinishFailedDockerOperation(snapshot.Id,child);throw new IOException("Docker не удалил образ. Проверьте используемые контейнеры.");}
            var imageIdRemoved=false;
            try
            {
                await EnsureAsync(owner,desktop,CancellationToken.None);
                var all=await runtime.ProbeAsync(owner,["--context",desktop.Identity.Context,"image","ls","--all","--no-trunc","--format","{{.ID}}"],CancellationToken.None);
                var ids=all.Split('\n',StringSplitOptions.RemoveEmptyEntries|StringSplitOptions.TrimEntries);
                await EnsureAsync(owner,desktop,CancellationToken.None);
                imageIdRemoved=!ids.Contains(image.Id,StringComparer.Ordinal);
            }
            catch(Exception error) when(error is IOException or TimeoutException or JsonException or UnauthorizedAccessException)
            { /* The tag is gone; retain ID pins until Docker confirms the ID is gone too. */ }
            await store.ClearDeletedImageAsync(desktop,image,CancellationToken.None,imageIdRemoved);
            registry.Release(snapshot.Id,0);
        }
        catch
        {
            if(registry.Active.Any(record=>record.Id==snapshot.Id))
            {
                if(child is null)registry.Release(snapshot.Id,0);
                else registry.Release(snapshot.Id);
            }
            throw;
        }
    }
    public async Task<DockerImage> PullAsync(OperationSnapshot owner,LocalDesktopInfo desktop,string reference,CancellationToken ct)
    {
        await EnsureAsync(owner,desktop,ct);
        using var operation=new DockerOperation(executable,registry,probeEnvironment);
        var result=await operation.PullAsync(owner,desktop.Identity.Context,reference,ct);
        if(!result.Succeeded||result.Image is null)throw new IOException(result.Uncertain?"Результат загрузки неизвестен. Проверьте Docker.":"Образ не загружен. Проверьте авторизацию registry.");
        await EnsureAsync(owner,desktop,ct);return result.Image;
    }
    public async Task LoginAsync(OperationSnapshot owner,LocalDesktopInfo desktop,string host,string user,string password,CancellationToken ct)
    {
        host=ServerRegistry.NormalizeHost(host);
        if(string.IsNullOrWhiteSpace(user)||user.Any(char.IsControl)||password.Any(character=>character is '\r' or '\n' or '\0'))
            throw new ArgumentException("Укажите логин и однострочный пароль или токен registry.");
        await EnsureAsync(owner,desktop,ct);
        var environment=DockerRuntime.CreateHostEnvironment(owner.Environment);
        if(probeEnvironment is not null)foreach(var pair in probeEnvironment)environment[pair.Key]=pair.Value;
        environment["DOCKER_CONFIG"]=RegistryDockerConfig.ForDesktop(owner);
        var snapshot=new OperationSnapshot(Guid.NewGuid(),owner.Project,OperationKind.DockerBuild,executable,
            ["--context",desktop.Identity.Context,"login","--username",user,"--password-stdin",host],owner.WorkingDirectory,environment,[],
            owner.SensitiveValues.Append(password).ToArray(),resourceKeys:["docker-login|"+host],dockerEndpoint:desktop.Identity.Endpoint,dockerContext:desktop.Identity.Context);
        await registry.ReserveAsync(snapshot,ct);
        CliInvocation? child=null;
        try
        {
            child=await new CliClient().StartAsync(snapshot,ct);registry.AttachProcess(snapshot.Id,child.Identity);
            await child.WriteInputAsync(password+"\n",ct);
            await foreach(var _ in child.Output.ReadAllAsync(ct)){}
            if(await child.Completion!=0){registry.FinishFailedDockerOperation(snapshot.Id,child);throw new IOException("Registry не принял логин или пароль.");}
            registry.Release(snapshot.Id,0);
        }
        catch
        {
            if(registry.Active.Any(record=>record.Id==snapshot.Id))registry.Release(snapshot.Id,child is null?0:null);
            throw;
        }
    }
}
