using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Shell;

public sealed partial class ShellViewModel
{
    internal int RemoteImagesRequest { get; private set; }
    internal void OpenRemoteImages()
    {
        if(RemoteWorkspace is null)return;
        SelectedSection=ServersSection;
        RemoteImagesRequest++;
        Changed(nameof(RemoteImagesRequest));
    }
    internal async Task SelectRemoteImageAsync(ServerImage image,CancellationToken ct,ServerProfileStore? targetStore=null,bool persist=true)
        => await CheckRemoteImageAsync(image,ct,targetStore,persist,select:true);

    internal Task ApproveRemoteImageAsync(ServerImage image,CancellationToken ct,ServerProfileStore targetStore)
        => CheckRemoteImageAsync(image,ct,targetStore,persist:true,select:false);

    private async Task CheckRemoteImageAsync(ServerImage image,CancellationToken ct,ServerProfileStore? targetStore,bool persist,bool select)
    {
        if(RemoteWorkspace is not {} workspace||Documents is not {} documents)throw new System.IO.IOException("Подключитесь к серверу.");
        if(!string.IsNullOrWhiteSpace(workspace.Profile.CiProvider))throw new System.IO.IOException("Образ управляется подключённым CI-провайдером.");
        if(!Operations.CanUseProject(documents.Project))throw new System.IO.IOException("Проект занят операцией.");
        using var lifetime=CancellationTokenSource.CreateLinkedTokenSource(ct,workspace.Connection);
        await using var tagLease=await Views.ServersView.AcquireServerTagLeaseAsync(workspace.Profile,image.Reference,lifetime.Token);
        var configPath = workspace.Profile.DockerConfigPath;
        var executionProfile = documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]);
        var requiresEdt = System.IO.File.Exists(documents.ConfigurationPath)
            ? ServerDirectRun.RequiresEdt(documents.ConfigurationPath, executionProfile) == true
            : Docker.ImageCompatibility.RequiresEdt(documents);
        var edtChecked = await Docker.ImageCompatibility.CheckRemoteAsync(workspace.Ssh,image.Id,requiresEdt,lifetime.Token,configPath);
        var current=await workspace.Ssh.RunAsync(ServerRegistry.DockerCommand(configPath)+" image inspect --format '{{.Id}}' -- "+ServerSsh.Quote(image.Reference),lifetime.Token);
        if(current.ExitCode!=0||current.Output.Trim()!=image.Id)throw new System.IO.IOException("Образ изменился во время проверки. Обновите список.");
        lifetime.Token.ThrowIfCancellationRequested();
        if(RemoteWorkspace!=workspace||Documents!=documents||!Operations.CanUseProject(documents.Project))
            throw new System.IO.IOException("Проект или подключение изменились.");
        if(!persist)return;
        var store=targetStore??new ServerProfileStore();
        var key=LocalProjectKey.From(documents);
        var updated=store.UpdateConnected(workspace.Profile,key,profile =>
        {
            if(!string.IsNullOrWhiteSpace(profile.CiProvider))throw new System.IO.IOException("Настройки сервера изменились.");
            if(!image.IsCiImage || !select) profile=ServerRunImages.WithApproval(profile,key,image,edtChecked);
            return select ? ServerRunImages.WithSelection(profile,key,image.Reference,image.Id) : profile;
        });
        RefreshConnectedProfile(updated);
    }
    internal int CurrentPcImagesRequest { get; private set; }
    internal Guid? RequestedCurrentPcBuild { get; private set; }
    internal void OpenCurrentPcImages(string? profile=null,Guid? operationId=null)
    {
        if(profile is not null && Run is { } run)
        {
            var target=run.Profiles.FirstOrDefault(item=>item.Name==profile);
            if(target is null || !run.InputsEditable && target!=run.SelectedProfile)
            {Error="Не удалось выбрать профиль для управления образом. Дождитесь завершения запуска.";return;}
            run.SelectedProfile=target;
        }
        ReturnToLocal();
        SelectedSection=ServersSection;
        RequestedCurrentPcBuild=operationId;
        CurrentPcImagesRequest++;
        Changed(nameof(CurrentPcImagesRequest));
    }
    private int localSection;
    private int lastLocalSection;
    private Guid? remoteProfileId;
    private RemoteWorkspace? connectedWorkspace;
    public event EventHandler? ServerDisconnectRequested;
    public ServerProfile? ConnectedServer { get; private set; }
    public bool IsServerConnected => ConnectedServer is not null;
    public string? ConnectedServerLabel => ConnectedServer is { } server ? $"{server.Name} · {server.Host}" : null;
    private string serversPageTitle = "Серверы";
    public string ServersPageTitle
    {
        get => serversPageTitle;
        internal set { serversPageTitle = value; Changed(); Changed(nameof(SectionTitle)); }
    }
    internal void SetConnectedServer(ServerProfile? profile)
    {
        ConnectedServer = profile;
        if (profile is null) connectedWorkspace = null;
        Changed(nameof(ConnectedServer));
        Changed(nameof(IsServerConnected));
        Changed(nameof(ConnectedServerLabel));
        Changed(nameof(CanEnterServerRun));
    }
    internal void SetConnectedWorkspace(RemoteWorkspace workspace)
    {
        if(workspace.Connection.IsCancellationRequested)return;
        connectedWorkspace=workspace;
        if(RemoteServer is null)localSection=SelectedSection==ServersSection?lastLocalSection:SelectedSection;
        RemoteWorkspace=workspace;
        RemoteServer=workspace.Profile;
        remoteProfileId=workspace.Profile.Id;
        requestedRemoteResult=null;
        SetConnectedServer(workspace.Profile);
        Changed(nameof(RemoteServer));Changed(nameof(RemoteServerLabel));
        NotifyRemoteNavigation();
    }
    internal void RefreshConnectedProfile(ServerProfile profile)
    {
        if(ConnectedServer?.Id!=profile.Id)return;
        SetConnectedServer(profile);
        if (connectedWorkspace is { } retained && retained.Profile != profile)
            connectedWorkspace = retained with { Profile = profile };
        if(RemoteWorkspace is not {} workspace || workspace.Profile==profile)return;
        RemoteWorkspace=connectedWorkspace is { } current && current.Ssh == workspace.Ssh && current.Connection == workspace.Connection
            ? current : workspace with {Profile=profile};
        RemoteServer=profile;
        Changed(nameof(RemoteServer));Changed(nameof(RemoteServerLabel));
    }
    private void DisconnectForProjectChange()
    {
        ServerDisconnectRequested?.Invoke(this, EventArgs.Empty);
        SetConnectedServer(null);
        ReturnToLocal();
    }
    public ServerProfile? RemoteServer { get; private set; }
    internal RemoteWorkspace? RemoteWorkspace { get; private set; }
    private (string Id,bool Direct)? requestedRemoteResult;
    internal void OpenRemoteResults(RemoteWorkspace workspace,string id,bool direct)
    {
        if(!ReferenceEquals(workspace,RemoteWorkspace) || workspace.Connection.IsCancellationRequested || string.IsNullOrWhiteSpace(id))return;
        requestedRemoteResult=(id,direct);
        SelectedSection=0;
    }
    internal string? TakeRemoteResult(bool direct)
    {
        if(requestedRemoteResult is not {} request || request.Direct!=direct)return null;
        requestedRemoteResult=null;
        return request.Id;
    }
    public bool ShowRemoteRun => SelectedSection == 0 && RemoteServer is not null;
    public bool CanEnterServerRun => SelectedSection == 0 && RemoteServer is null &&
        connectedWorkspace is { } connected && !connected.Connection.IsCancellationRequested;
    internal void ShowServerRunMode()
    {
        if (CanEnterServerRun && connectedWorkspace is { } connected)
            OpenRemoteSection(connected, 0);
    }

    internal void ShowLocalRunMode() => ReturnToLocal(0);
    public bool ShowRemoteHistory => SelectedSection == 7 && RemoteServer is not null;
    public bool ShowLocalRun => SelectedSection == 0 && RemoteServer is null && HasProject;
    public bool ShowLocalHistory => SelectedSection == 7 && RemoteServer is null && HasProject;
    public string? RemoteServerLabel => RemoteServer is { } profile ? $"{profile.Name} · {profile.Host}" : null;

    public void OpenRemoteSection(ServerProfile profile, int section)
    {
        if (section is not (0 or 7)) throw new ArgumentOutOfRangeException(nameof(section));
        if (RemoteServer is null) localSection = SelectedSection == ServersSection ? lastLocalSection : SelectedSection;
        remoteProfileId = profile.Id;
        RemoteServer = profile;
        Changed(nameof(RemoteServer));
        Changed(nameof(RemoteServerLabel));
        SelectedSection = section;
    }

    internal void OpenRemoteSection(RemoteWorkspace workspace, int section)
    {
        if (connectedWorkspace is { } connected && connected.Profile.Id == workspace.Profile.Id &&
            connected.Ssh == workspace.Ssh && connected.Connection == workspace.Connection)
            workspace = connected;
        if(!ReferenceEquals(RemoteWorkspace,workspace))requestedRemoteResult=null;
        RemoteWorkspace = workspace;
        OpenRemoteSection(workspace.Profile, section);
    }

    public void ReturnToLocal() => ReturnToLocal(localSection);

    private void ReturnToLocal(int section)
    {
        if (RemoteServer is null) return;
        RemoteServer = null;
        RemoteWorkspace = null;
        requestedRemoteResult=null;
        remoteProfileId = null;
        Changed(nameof(RemoteServer));
        Changed(nameof(RemoteServerLabel));
        SelectedSection = section;
    }

    internal void NotifyServerDisconnected(Guid? profileId)
    {
        if (profileId is not null && connectedWorkspace?.Profile.Id == profileId)
            SetConnectedServer(null);
        if (profileId is not null && profileId == remoteProfileId)
        {
            var section = SelectedSection;
            ReturnToLocal(section is 0 or ServersSection ? section : localSection);
        }
    }

    private void NotifyRemoteNavigation()
    {
        if (RemoteServer is null && SelectedSection != ServersSection) lastLocalSection = SelectedSection;
        Changed(nameof(ShowRemoteRun));
        Changed(nameof(ShowRemoteHistory));
        Changed(nameof(ShowLocalRun));
        Changed(nameof(CanEnterServerRun));
        Changed(nameof(ShowLocalHistory));
        Changed(nameof(IsEmpty));
    }
}
