using System.IO;

namespace V8Ci.Gui.Servers;

internal sealed class ServerStorageSsh(ServerSsh transport) : IServerSsh
{
    internal static IServerSsh Protect(IServerSsh transport) =>
        transport is ServerSsh remote ? new ServerStorageSsh(remote) : transport;

    internal static string ProtectCommand(string command) => "bash -c " + ServerSsh.Quote("""
        exec 191</srv || exit 75
        flock -sn 191 || exit 75
        gate=/run/v8-ci-maintenance.lock
        if [ -e "$gate" ] || [ -L "$gate" ]; then
            [ ! -L "$gate" ] && [ -f "$gate" ] || exit 75
            exec 190<"$gate" || exit 75
            [ "$(stat -Lc '%u:%a:%h:%d:%i' /proc/$$/fd/190)" = "$(stat -c '%u:%a:%h:%d:%i' "$gate")" ] || exit 75
            [ "$(stat -c '%u:%a:%h' "$gate")" = 0:644:1 ] || exit 75
            flock -sn 190 || exit 75
            bash -c "$1" 190<&- 191<&-
        else
            bash -c "$1" 191<&-
        fi
        exit "$?"
        """) + " v8-ci-storage " + ServerSsh.Quote(command);

    public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null,
        TimeSpan? timeout = null)
    {
        var (prepared, input) = ServerSsh.PrepareScriptTransport(command, standardInput);
        return transport.RunAsync(ProtectCommand(prepared), ct, input, timeout);
    }

    public Task<ServerCommandResult> RunBinaryAsync(string command, Stream input, CancellationToken ct, TimeSpan timeout) =>
        transport.RunBinaryAsync(ProtectCommand(command), input, ct, timeout);

    public Task UploadAsync(Stream source, string remotePath, CancellationToken ct) =>
        transport.UploadAsync(source, remotePath, ct);

    public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) =>
        transport.DownloadAsync(remotePath, target, ct);
}
