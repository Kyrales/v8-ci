using System.IO;

namespace V8Ci.Gui.Servers;

internal sealed class RemoteMaintenanceLock(IServerSsh ssh,string path,string owner)
{
    private readonly string active = ServerSsh.Quote(ServerSsh.ValidateAbsolutePath(path));
    private readonly string marker = ServerSsh.Quote(path + "/gui-owner");
    private readonly string staging = ServerSsh.Quote(path + ".gui-start-" + ValidateOwner(owner));
    private readonly string released = ServerSsh.Quote(path + ".gui-done-" + ValidateOwner(owner));
    private readonly string ownerValue = ServerSsh.Quote(owner);

    // Prepare the marker before claiming the shared directory; move the directory as a unit.
    public async Task<bool> AcquireAsync(CancellationToken ct)
    {
        var command = $"umask 077; exec 9>{staging}.lock; flock -n 9 || exit 7; mkdir -- {staging} && printf '%s\\n' {ownerValue} > {staging}/gui-owner || exit 7; " +
            $"mv -T -n -- {staging} {active} || exit 7; " +
            $"if [ -d {staging} ]; then rm -- {staging}/gui-owner && rmdir -- {staging} || exit 7; exit 8; fi; " +
            $"[ \"$(cat -- {marker})\" = {ownerValue} ]";
        var result = await ssh.RunAsync(command,ct);
        if (result.ExitCode == 8) return false;
        if (result.ExitCode != 0) throw new IOException("Не удалось подтвердить создание блокировки. Проверьте состояние операции.");
        return true;
    }

    public async Task<bool> IsOwnedAsync(CancellationToken ct)
    {
        var result = await ssh.RunAsync($"[ \"$(cat -- {marker} 2>/dev/null)\" = {ownerValue} ]",ct);
        return result.ExitCode == 0;
    }

    public async Task<bool> WasReleasedAsync(CancellationToken ct)
    {
        var result = await ssh.RunAsync($"[ \"$(cat -- {released}/gui-owner 2>/dev/null)\" = {ownerValue} ] || " +
            $"{{ [ ! -e {active} ] && [ ! -e {staging} ]; }}",ct);
        return result.ExitCode == 0;
    }

    public async Task<bool> AbandonUnclaimedAsync(CancellationToken ct)
    {
        var command = $"umask 077; exec 9>{staging}.lock; flock -n 9 || exit 45; " +
            $"[ \"$(cat -- {marker} 2>/dev/null)\" != {ownerValue} ] && [ -d {staging} ] && [ ! -L {staging} ] && [ -O {staging} ] || exit 45; " +
            $"rm -f -- {staging}/gui-owner && rmdir -- {staging}";
        return (await ssh.RunAsync(command,ct)).ExitCode == 0;
    }

    public async Task ReleaseAsync(CancellationToken ct)
    {
        var result = await ssh.RunAsync($"[ \"$(cat -- {marker})\" = {ownerValue} ] && " +
            $"mv -T -n -- {active} {released} && [ \"$(cat -- {released}/gui-owner)\" = {ownerValue} ]",ct);
        if (result.ExitCode != 0) throw new IOException("Не удалось снять блокировку этой операции.");
    }

    public async Task CleanupAsync(CancellationToken ct)
    {
        await ssh.RunAsync($"if [ \"$(cat -- {released}/gui-owner 2>/dev/null)\" = {ownerValue} ]; then rm -- {released}/gui-owner && rmdir -- {released}; fi; rm -f -- {staging}.lock",ct);
    }

    private static string ValidateOwner(string owner) => Guid.TryParseExact(owner,"N",out _) ? owner : throw new ArgumentException("Некорректная запись блокировки.");
}
