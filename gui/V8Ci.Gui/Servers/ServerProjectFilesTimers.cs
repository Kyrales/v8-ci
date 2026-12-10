using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Servers;

internal static class ServerProjectFilesTimers
{
    internal sealed record Status(string Description, IReadOnlyList<string> Roots);
    private sealed record Timer(string Unit, string Retention, string Calendar, string Next, bool Active,
        string? Root, string? RootId, string? Policy, string? Timezone = null);

    internal static async Task<string> ReadAsync(IServerSsh ssh, ServerProfile profile, TimeSpan timeout, CancellationToken ct)
        => (await ReadStatusAsync(ssh, profile, timeout, ct).ConfigureAwait(false)).Description;

    internal static async Task<Status> ReadStatusAsync(IServerSsh ssh, ServerProfile profile, TimeSpan timeout, CancellationToken ct)
    {
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        { profile.BinaryPath, profile.PolicyPath, profile.StateRoot, Sweep = ServerDirectCleanup.Sweep.Replace("\r\n", "\n") }));
        var script = DockerRecipeTemplate.Render("project-files-timers.py", new Dictionary<string, string>(), false);
        var result = await ssh.RunAsync("# v8-ci-project-files-timers\npython3 - " + ServerSsh.Quote(payload), ct, script, timeout).WaitAsync(ct).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new IOException("Расписание недоступно");
        var timers = JsonSerializer.Deserialize<Timer[]>(result.Output) ?? [];
        var descriptions = new List<string>();
        var confirmed = new List<string>();
        var ciConfirmed = false;
        var sshConfirmed = false;
        foreach (var timer in timers)
        {
            if (!timer.Active || string.IsNullOrWhiteSpace(timer.Calendar) || string.IsNullOrWhiteSpace(timer.Next)) continue;
            string[] roots;
            if (timer.Root is { } direct)
                roots = direct == profile.StateRoot.TrimEnd('/') + "/direct" ? [direct] : [];
            else roots = PolicyRoots(timer.Policy, timer.RootId);
            if (roots.Length == 0) continue;
            confirmed.AddRange(roots);
            if (timer.Root is null) ciConfirmed = true; else sshConfirmed = true;
            descriptions.Add($"{(timer.Root is null ? "CI" : "SSH")}. Срок хранения {timer.Retention}. Расписание {timer.Calendar}. {(timer.Timezone is { Length: > 0 } zone ? "Часовой пояс сервера " + zone + ". " : "")}Следующий запуск {timer.Next}. Каталоги {string.Join(", ", roots)}.");
        }
        if (!ciConfirmed) descriptions.Add("CI. Расписание недоступно.");
        if (!sshConfirmed) descriptions.Add("SSH. Расписание недоступно.");
        return new("1. Автоматически очищать старые данные v8-ci. " + string.Join(" ", descriptions), confirmed.Distinct(StringComparer.Ordinal).ToArray());
    }

    internal static string[] PolicyRoots(string? text, string? rootId = null)
    {
        if (text is null) return [];
        try
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(text));
            var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
            var continuation = (YamlMappingNode)root.Children[new YamlScalarNode("continuation")];
            var managed = (YamlMappingNode)continuation.Children[new YamlScalarNode("managed_state_roots")];
            return managed.Children.Where(pair => rootId is null || ((YamlScalarNode)pair.Key).Value == rootId)
                .Select(pair => ServerSsh.ValidateAbsolutePath(((YamlScalarNode)pair.Value).Value ?? ""))
                .Where(path => path != "/").Distinct(StringComparer.Ordinal).ToArray();
        }
        catch (Exception error) when (error is YamlDotNet.Core.YamlException or InvalidCastException or KeyNotFoundException
            or InvalidOperationException or ArgumentException) { return []; }
    }
}
