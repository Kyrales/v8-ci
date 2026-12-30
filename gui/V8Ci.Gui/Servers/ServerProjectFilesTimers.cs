using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using YamlDotNet.RepresentationModel;

namespace V8Ci.Gui.Servers;

internal static class ServerProjectFilesTimers
{
    internal sealed record RetentionRule(string Root, TimeSpan Age);
    internal sealed record Status(string Description, IReadOnlyList<RetentionRule> Rules, IReadOnlyList<ProjectFiles.ProjectFileNode> ServicePaths);
    private sealed record Timer(string Unit, string Retention, string Calendar, string Next, bool Active,
        string? Root, string? RootId, string? Policy, string? Timezone = null, string? ScriptPath = null);

    internal static async Task<string> ReadAsync(IServerSsh ssh, ServerProfile profile, TimeSpan timeout, CancellationToken ct)
        => (await ReadStatusAsync(ssh, profile, timeout, ct).ConfigureAwait(false)).Description;

    internal static async Task<Status> ReadStatusAsync(IServerSsh ssh, ServerProfile profile, TimeSpan timeout, CancellationToken ct)
    {
        var payload = Convert.ToBase64String(JsonSerializer.SerializeToUtf8Bytes(new
        { profile.BinaryPath, profile.PolicyPath, profile.StateRoot, profile.Username, Sweep = ServerDirectCleanup.Sweep.Replace("\r\n", "\n") }));
        var script = DockerRecipeTemplate.Render("project-files-timers.py", new Dictionary<string, string>(), false);
        var result = await ssh.RunAsync("# v8-ci-project-files-timers\npython3 - " + ServerSsh.Quote(payload), ct, script, timeout).WaitAsync(ct).ConfigureAwait(false);
        if (result.ExitCode != 0) throw new IOException("Расписание недоступно");
        var timers = JsonSerializer.Deserialize<Timer[]>(result.Output) ?? [];
        var descriptions = new List<string>();
        var confirmed = new List<RetentionRule>();
        var ciConfirmed = false;
        var sshConfirmed = false;
        var servicePaths = new List<ProjectFiles.ProjectFileNode>();
        foreach (var timer in timers)
        {
            if (!timer.Active || string.IsNullOrWhiteSpace(timer.Calendar) || string.IsNullOrWhiteSpace(timer.Next)) continue;
            string[] roots;
            if (timer.Root is { } direct)
                roots = direct == profile.StateRoot.TrimEnd('/') + "/direct" ? [direct] : [];
            else roots = PolicyRoots(timer.Policy, timer.RootId);
            var age = RetentionAge(timer.Retention);
            if (roots.Length == 0 || age is null) continue;
            confirmed.AddRange(roots.Select(root => new RetentionRule(root, age.Value)));
            if (timer.Root is null) ciConfirmed = true; else sshConfirmed = true;
            if (timer.Root is not null && timer.ScriptPath is { } scriptPath
                && System.Text.RegularExpressions.Regex.IsMatch(scriptPath, @"\A/etc/v8-ci/(?:v8-ci-direct-clean-[a-f0-9]{16}|direct-clean)\.py\z"))
                servicePaths.Add(new(System.IO.Path.GetFileName(scriptPath), scriptPath, ProjectFiles.ProjectFileKind.File)
                { Description = "Скрипт подтверждённого таймера очистки SSH-запусков" });
            if (timer.Root is null && DurableLockRoot(timer.Policy) is { } locks)
            {
                var identity = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(profile.BinaryPath + "\0" + profile.PolicyPath)))[..16];
                var parent = profile.PolicyPath[..profile.PolicyPath.LastIndexOf('/')];
                var folder = profile.BinaryPath == "/usr/local/bin/v8-ci" && profile.PolicyPath == "/srv/v8-ci/policy.yaml"
                    && profile.StateRoot == "/srv/v8-ci" ? parent + "/auto-clean" : parent + "/.v8-ci-auto-clean/" + identity;
                if (locks == folder + "/locks") servicePaths.Add(new("auto-clean", folder, ProjectFiles.ProjectFileKind.Directory)
                { Description = "Служебные данные подтверждённого таймера очистки CI" });
            }
            descriptions.Add($"{(timer.Root is null ? "CI" : "SSH")}. Срок хранения {timer.Retention}. Расписание {timer.Calendar}. {(timer.Timezone is { Length: > 0 } zone ? "Часовой пояс сервера " + zone + ". " : "")}Следующий запуск {timer.Next}. Каталоги {string.Join(", ", roots)}.");
        }
        if (!ciConfirmed) descriptions.Add("CI. Расписание недоступно.");
        if (!sshConfirmed) descriptions.Add("SSH. Расписание недоступно.");
        return new("1. Автоматически очищать старые данные v8-ci. " + string.Join(" ", descriptions), confirmed.Distinct().ToArray(), servicePaths.DistinctBy(node => node.Path).ToArray());
    }

    private static TimeSpan? RetentionAge(string value)
    {
        var days = value.EndsWith(" дн.", StringComparison.Ordinal) || value.EndsWith('d');
        var number = value.EndsWith(" дн.", StringComparison.Ordinal) ? value[..^4] : value.Length > 1 ? value[..^1] : "";
        if (!int.TryParse(number, out var amount) || amount <= 0 || (!days && !value.EndsWith('h'))) return null;
        var hours = (long)amount * (days ? 24 : 1);
        return hours <= 3650L * 24 ? TimeSpan.FromHours(hours) : null;
    }

    internal static string[] PolicyRoots(string? text, string? rootId = null, bool strict = false)
        => ManagedRoots(text, strict, rootId).Values.Distinct(StringComparer.Ordinal).ToArray();

    internal static Dictionary<string, string> ManagedRoots(string? text, bool strict = false, string? rootId = null)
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
                .Select(pair => (Id: ((YamlScalarNode)pair.Key).Value ?? "",
                    Path: ServerSsh.ValidateAbsolutePath(((YamlScalarNode)pair.Value).Value ?? "")))
                .Where(pair => strict || pair.Path != "/")
                .ToDictionary(pair => pair.Id, pair => pair.Path, StringComparer.Ordinal);
        }
        catch (Exception error) when (error is YamlDotNet.Core.YamlException or InvalidCastException or KeyNotFoundException
            or InvalidOperationException or ArgumentException)
        {
            if (strict) throw new InvalidDataException("Пути политики v8-ci не удалось проверить.", error);
            return [];
        }
    }

    internal static string? DurableLockRoot(string? text, bool strict = false)
    {
        if (text is null) return null;
        try
        {
            var yaml = new YamlStream();
            yaml.Load(new StringReader(text));
            var root = (YamlMappingNode)yaml.Documents.Single().RootNode;
            var continuation = (YamlMappingNode)root.Children[new YamlScalarNode("continuation")];
            if (!continuation.Children.TryGetValue(new YamlScalarNode("durable_lock_root"), out var node))
                return null;
            var path = ServerSsh.ValidateAbsolutePath(((YamlScalarNode)node).Value ?? "");
            return path == "/" && !strict ? null : path;
        }
        catch (Exception error) when (error is YamlDotNet.Core.YamlException or InvalidCastException or KeyNotFoundException
            or InvalidOperationException or ArgumentException)
        {
            if (strict) throw new InvalidDataException("Путь к блокировкам v8-ci не удалось проверить.", error);
            return null;
        }
    }
}
