using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Servers;

internal sealed record RemoteRun(string Root, string Id, string PipelineId, string Phase, string? Terminal, IReadOnlyList<ObservedStage> Stages)
{
    public IReadOnlyDictionary<string,string> Logs { get; init; } = new Dictionary<string,string>();
    public IReadOnlyList<PlannedStage> Plan { get; init; } = [];
    public string StateJson { get; init; } = "";
    public string PlanJson { get; init; } = "";
    public DateTimeOffset? StartedAt { get; init; }
    public string Label => $"{StartedAt?.ToLocalTime().ToString("dd.MM.yyyy HH:mm:ss") ?? "Время не указано"} · {Id}";
}

internal sealed class RemoteRunSource(IServerSsh ssh, string stateRoot, string project, string provider)
{
    internal static string RelativePipelinePath(string project, string pipelineId)
    {
        if (!ManagedHistoryIdentity.ValidProject(project) || !ManagedHistoryIdentity.SafeComponent(pipelineId))
            throw new ArgumentException("Некорректная идентичность удалённого запуска.");
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(project))) + "/" + pipelineId;
    }

    internal static string CanonicalProject(CiProjectLink link) =>
        link.WebUrl.GetLeftPart(UriPartial.Authority).ToLowerInvariant() + "/" + link.ProjectPath.ToLowerInvariant();

    internal static IReadOnlyList<CiPipeline> HistoryPipelines(IEnumerable<RemoteRun> runs) =>
        runs.Where(run => run.Phase == "terminal")
            .GroupBy(run => run.PipelineId,StringComparer.Ordinal)
            .OrderByDescending(group => long.TryParse(group.Key,out var id) ? id : 0)
            .Select(group => new CiPipeline(group.Key,group.Key,"","","—",null,null,null))
            .ToArray();

    internal static string ExecutablePlanHash(string json)
    {
        var compact = new StringBuilder(json.Length);
        var quoted = false;
        var escaped = false;
        foreach (var character in json)
        {
            if (quoted || character is not (' ' or '\r' or '\n' or '\t')) compact.Append(character);
            if (escaped) escaped = false;
            else if (quoted && character == '\\') escaped = true;
            else if (character == '"') quoted = !quoted;
        }
        return Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(compact.ToString())));
    }

    public async Task<IReadOnlyList<RemoteRun>> ListAsync(string? pipelineId,CancellationToken ct)
    {
        var root = ServerSsh.ValidateAbsolutePath(stateRoot).TrimEnd('/');
        var projectFolder = RelativePipelinePath(project,"placeholder").Split('/')[0];
        var prefix = root + "/" + projectFolder;
        var search = pipelineId is null ? prefix : root + "/" + RelativePipelinePath(project,pipelineId);
        var depth = pipelineId is null ? 2 : 1;
        var quoted = ServerSsh.Quote(search);
        var limit = pipelineId is null ? "sort -Vr | head -n 64" : "head -n 65";
        var result = await ssh.RunAsync($"if [ -d {quoted} ]; then [ \"$(realpath -e -- {quoted})\" = {quoted} ] || exit 42; find -P {quoted} -mindepth {depth} -maxdepth {depth} -type d -print | {limit}; fi",ct);
        if (result.ExitCode != 0) throw new IOException("Каталог удалённой истории недоступен или содержит перенаправление.");
        var paths = result.Output.Split('\n',StringSplitOptions.RemoveEmptyEntries);
        if (paths.Length > 64) throw new IOException("Слишком много удалённых запусков. Выберите pipeline.");
        var runs = new List<RemoteRun>();
        foreach (var path in paths)
        {
            var parts = path.Split('/');
            if (parts.Length < 2 || !Guid.TryParseExact(parts[^1],"D",out var id) || !ManagedHistoryIdentity.SafeComponent(parts[^2]) ||
                path != prefix + "/" + parts[^2] + "/" + id.ToString("D") || (pipelineId is not null && pipelineId != parts[^2])) continue;
            var observation = await ReadAsync(path,parts[^2],parts[^1],ct);
            if (observation is not null) runs.Add(observation);
            else if(pipelineId is not null)
                throw new IOException("Каталог запуска существует, но его состояние временно недоступно или не подтверждено.");
        }
        return runs;
    }

    private async Task<RemoteRun?> ReadAsync(string root,string pipeline,string id,CancellationToken ct)
    {
        try
        {
            var identityText = await ReadFile(root,"identity.json",ct);
            var contextText = await ReadFile(root,"ci-context.json",ct);
            var planText = await ReadFile(root,"executable-plan.json",ct);
            var displayPlanText = await ReadFile(root,"plan.json",ct);
            var stateText = await ReadFile(root,"run.json",ct);
            using var identity = JsonDocument.Parse(identityText);
            using var context = JsonDocument.Parse(contextText);
            using var plan = JsonDocument.Parse(planText);
            using var state = JsonDocument.Parse(stateText);
            var i = identity.RootElement;
            var c = context.RootElement;
            var s = state.RootElement;
            StrictJson.RequireUniqueKeys(i);
            StrictJson.RequireUniqueKeys(c);
            StrictJson.RequireUniqueKeys(s);
            StrictJson.RequireUniqueKeys(plan.RootElement);
            if (i.GetProperty("project").GetString() != project || c.GetProperty("project").GetString() != project ||
                i.GetProperty("pipeline_id").GetString() != pipeline || c.GetProperty("pipeline_id").GetString() != pipeline ||
                i.GetProperty("run_id").GetString() != id || c.GetProperty("provider").GetString() != provider ||
                i.GetProperty("commit_sha").GetString() != c.GetProperty("commit_sha").GetString() ||
                !ManagedHistoryIdentity.MatchesContextHash(c,i.GetProperty("ci_context_sha256").GetString()) ||
                !ExecutablePlanHash(planText).Equals(i.GetProperty("plan_sha256").GetString(),StringComparison.OrdinalIgnoreCase)) return null;
            ServerSsh.ValidateAbsolutePath(i.GetProperty("binary").GetProperty("canonical_path").GetString() ?? "");
            var lifecycle = s.GetProperty("lifecycle");
            var phase = lifecycle.GetProperty("phase").GetString() ?? "";
            if (phase is not ("running" or "cleanup-pending" or "terminalizing" or "terminal")) return null;
            var planned = plan.RootElement.GetProperty("nodes").EnumerateArray()
                .ToDictionary(node => node.GetProperty("id").GetString()!,node => node.GetProperty("ordinal").GetInt32(),StringComparer.Ordinal);
            var displayPlan = CliPlan.Parse(displayPlanText);
            if (displayPlan.Count != planned.Count ||
                displayPlan.Any(stage => !planned.TryGetValue(stage.Id,out var ordinal) || stage.Order != ordinal + 1 ||
                    stage.PredecessorIds.Any(id => !planned.ContainsKey(id)))) return null;
            var states = new List<ObservedStage>();
            foreach (var stage in s.GetProperty("states").EnumerateObject())
            {
                if (states.Count >= 4096 || !planned.ContainsKey(stage.Name) || !ManagedHistoryIdentity.SafeComponent(stage.Name)) return null;
                var status = stage.Value.GetProperty("state").GetString() ?? "";
                var decision = GatewayResult.Read(s, stage.Name, status);
                var gateway = displayPlan.First(item => item.Id == stage.Name).Gateway;
                if (decision is not null) decision.Validate(gateway ?? throw new JsonException());
                else if (gateway is not null && status == "succeeded") throw new JsonException();
                states.Add(new(stage.Name,status,[],null) { GatewayDecision = decision, SkipReason = ObservedStage.ReadSkipReason(stage.Value) });
            }
            var logs = new Dictionary<string,string>(StringComparer.Ordinal);
            var filenames = new HashSet<string>(StringComparer.Ordinal);
            if (s.TryGetProperty("stage_logs",out var metadata))
                foreach (var log in metadata.EnumerateObject())
                {
                    if (log.Name != log.Value.GetProperty("step_id").GetString() || !planned.TryGetValue(log.Name,out var ordinal) ||
                        ordinal != log.Value.GetProperty("plan_position").GetInt32() ||
                        log.Value.GetProperty("relative_path").GetString() is not { } name || !ValidLogFile(log.Name,name) ||
                        !filenames.Add(name)) return null;
                    logs.Add(log.Name,name);
                }
            var ordered = states.OrderBy(stage => planned[stage.Id]).ToArray();
            return new RemoteRun(root,id,pipeline,phase,s.TryGetProperty("terminal_exit",out var exit) ? exit.GetString() : null,ordered)
            { Logs = logs,Plan = displayPlan,StateJson = stateText,PlanJson = displayPlanText,
                StartedAt = s.TryGetProperty("started_unix_ms",out var started) && started.TryGetInt64(out var ms) && ms > 0 ? DateTimeOffset.FromUnixTimeMilliseconds(ms) : null };
        }
        catch (Exception error) when (error is JsonException or IOException and not ServerHostKeyException or ArgumentException or InvalidOperationException or KeyNotFoundException) { return null; }
    }

    public Task<string> ReadLogAsync(RemoteRun run,string stage,CancellationToken ct)
    {
        if (!run.Stages.Any(item => item.Id == stage) || !ManagedHistoryIdentity.SafeComponent(stage))
            throw new ArgumentException("Неизвестный этап.");
        var expected = stateRoot.TrimEnd('/') + "/" + RelativePipelinePath(project,run.PipelineId) + "/" + run.Id;
        if (run.Root != expected || !Guid.TryParseExact(run.Id,"D",out _)) throw new ArgumentException("Неизвестный запуск.");
        if (!run.Logs.TryGetValue(stage,out var name) || !ValidLogFile(stage,name))
            return Task.FromResult("Журнал этапа ещё недоступен.");
        return ReadFile(run.Root,name,ct,tail:true);
    }

    private static bool ValidLogFile(string stage,string name)
    {
        var stem = stage.ToLowerInvariant().Replace('.','_');
        return name == stem + ".log" || name == stem + "__" +
            Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(stage)))[..12] + ".log";
    }

    private async Task<string> ReadFile(string root,string name,CancellationToken ct,bool tail = false)
    {
        var path = ServerSsh.Quote(root + "/" + name);
        var command = tail ? $"tail -c 1048576 -- {path}" : $"head -c 1048577 -- {path}";
        var result = await ssh.RunAsync($"[ -f {path} ] && [ \"$(realpath -e -- {path})\" = {path} ] && {command}",ct);
        if (result.ExitCode != 0 || Encoding.UTF8.GetByteCount(result.Output) > 1048576)
            throw new IOException("Файл удалённого запуска недоступен.");
        return result.Output;
    }
}
