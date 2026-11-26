using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Shell;

public sealed partial class ShellViewModel
{
    private int localSection;
    private int lastLocalSection;
    private Guid? remoteProfileId;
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
        Changed(nameof(ConnectedServer));
        Changed(nameof(IsServerConnected));
        Changed(nameof(ConnectedServerLabel));
    }
    private void DisconnectForProjectChange()
    {
        ServerDisconnectRequested?.Invoke(this, EventArgs.Empty);
        SetConnectedServer(null);
        ReturnToLocal();
    }
    public ServerProfile? RemoteServer { get; private set; }
    internal RemoteWorkspace? RemoteWorkspace { get; private set; }
    public bool ShowRemoteRun => SelectedSection == 0 && RemoteServer is not null;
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
        RemoteWorkspace = workspace;
        OpenRemoteSection(workspace.Profile, section);
    }

    public void ReturnToLocal()
    {
        if (RemoteServer is null) return;
        RemoteServer = null;
        RemoteWorkspace = null;
        remoteProfileId = null;
        Changed(nameof(RemoteServer));
        Changed(nameof(RemoteServerLabel));
        SelectedSection = localSection;
    }

    internal void NotifyServerDisconnected(Guid? profileId)
    {
        if (profileId is not null && profileId == remoteProfileId)
        {
            var section = SelectedSection;
            ReturnToLocal();
            if (section == ServersSection) SelectedSection = ServersSection;
        }
    }

    private void NotifyRemoteNavigation()
    {
        if (RemoteServer is null && SelectedSection != ServersSection) lastLocalSection = SelectedSection;
        Changed(nameof(ShowRemoteRun));
        Changed(nameof(ShowRemoteHistory));
        Changed(nameof(ShowLocalRun));
        Changed(nameof(ShowLocalHistory));
        Changed(nameof(IsEmpty));
    }
}
