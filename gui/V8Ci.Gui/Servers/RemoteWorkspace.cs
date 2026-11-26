namespace V8Ci.Gui.Servers;

internal sealed record RemoteWorkspace(ServerProfile Profile, IServerSsh Ssh, CancellationToken Connection);
