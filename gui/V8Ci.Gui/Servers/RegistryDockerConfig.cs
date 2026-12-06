using System.IO;
using System.Text.Json;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Servers;

internal static class RegistryDockerConfig
{
    internal static string ForDesktop(OperationSnapshot owner)
    {
        var environment = DockerRuntime.CreateHostEnvironment(owner.Environment);
        var path = environment.GetValueOrDefault("DOCKER_CONFIG");
        return Path.GetFullPath(string.IsNullOrWhiteSpace(path)
            ? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".docker")
            : path, owner.WorkingDirectory);
    }

    internal static async Task<string> ForServerAsync(IServerSsh ssh, ServerProfile profile, CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(profile.DockerConfigPath))
            return ServerSsh.ValidateAbsolutePath(profile.DockerConfigPath);
        var result = await ssh.RunAsync("python3 -c 'import os; print(os.path.abspath(os.environ.get(\"DOCKER_CONFIG\") or os.path.expanduser(\"~/.docker\")))'", ct);
        if (result.ExitCode != 0) throw new IOException("Не удалось определить каталог авторизации Docker на сервере.");
        return ServerSsh.ValidateAbsolutePath(result.Output.Trim());
    }

    internal static string ServerKey(ServerProfile profile, string config) =>
        JsonSerializer.Serialize(new object?[] { profile.Host.ToUpperInvariant(), profile.Port,
            profile.Username, profile.HostKeyFingerprint, config });
}
