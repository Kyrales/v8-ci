using System.Globalization;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace V8Ci.Gui.Servers;

public sealed record CiRef(string Name, bool IsTag)
{
    public string Label => IsTag ? $"{Name} · тег" : $"{Name} · ветка";
}
public sealed record CiPipeline(string Id, string LocalId, string ProjectId, string Ref, string Status,
    string? Commit, Uri? WebUrl, DateTimeOffset? CreatedAt)
{
    public string Label => $"#{LocalId} · {Ref} · {Status}";
    public long? DurationMs { get; init; }
    public string StartedLabel=>CreatedAtLocal?.ToString("dd.MM.yyyy HH:mm:ss")??"Дата неизвестна";
    public string DurationLabel=>DurationMs is >=0 and <=315537897599999?TimeSpan.FromMilliseconds(DurationMs.Value).ToString(@"hh\:mm\:ss"):"Нет данных";
    public string StatusLabel=>Status switch {"success"=>"Успешно","failed"=>"Ошибка","canceled" or "cancelled"=>"Отменено","skipped"=>"Пропущено","running"=>"В работе","pending" or "created" or "waiting_for_resource" or "preparing" or "manual" or "scheduled"=>"Ожидает",_=>Status};
    public DateTimeOffset? CreatedAtLocal => CreatedAt?.ToLocalTime();
}
public sealed record CiPipelineLaunch(string? Id, bool OutcomeUnknown);
public sealed record CiJob(string Id, string LocalId, string PipelineId, string Name, string Stage, string Status,
    string? Runner, Uri? WebUrl)
{
    public DateTimeOffset? StartedAt { get; init; }
    public DateTimeOffset? FinishedAt { get; init; }
    public DateTimeOffset? CreatedAt { get; init; }
    public string Label => $"{Name} · {Status}";
    public DateTimeOffset? StartedAtLocal => StartedAt?.ToLocalTime();
}
public sealed record GitLabRunner(long Id, string Description, bool Paused, string RunnerType, IReadOnlyList<string> ProjectIds);
public sealed record GitLabImageVariable(string Value, string EnvironmentScope, string VariableType,
    bool Masked, bool Protected, bool Raw, bool? Hidden, string? Description);

public sealed class CiProviderClient : IDisposable
{
    private const int PageSize = 100;
    private const int MaxPages = 500;
    private const string ImageVariable = "V8_CI_IMAGE";
    private static readonly string[] ActivePipelines =
        ["created", "waiting_for_resource", "preparing", "waiting_for_callback", "pending", "running", "canceling", "scheduled", "manual"];
    private static readonly string[] ActiveRunnerJobs = ["running", "canceling", "preparing", "waiting_for_callback"];
    private readonly HttpClient http;

    public CiProviderClient() : this(new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false }) { }

    public CiProviderClient(HttpMessageHandler handler)
    {
        if (handler is HttpClientHandler clientHandler)
            clientHandler.AllowAutoRedirect = false;
        else if (handler is SocketsHttpHandler socketsHandler)
            socketsHandler.AllowAutoRedirect = false;
        http = new HttpClient(handler)
        {
            Timeout = TimeSpan.FromSeconds(30),
            MaxResponseContentBufferSize = 32 * 1024 * 1024
        };
    }

    public void Dispose() => http.Dispose();

    public async Task<CiProjectLink> VerifyAsync(CiProjectLink link, string token, CancellationToken ct)
    {
        string route = link.Provider == CiProvider.GitLab ? "projects/" + Escape(link.ProjectPath) : GitFlicProject(link);
        var project = await GetAsync(link, token, route, ct);
        if (link.Provider == CiProvider.GitLab)
        {
            if (Required(project, "path_with_namespace") != link.ProjectPath ||
                !Uri.TryCreate(Text(project, "web_url"), UriKind.Absolute, out var canonical) ||
                canonical.UserInfo.Length != 0 || canonical.Query.Length != 0 || canonical.Fragment.Length != 0 ||
                !CiProjectLink.SameOrigin(canonical, link.WebUrl) ||
                canonical.AbsolutePath.TrimEnd('/') != link.WebUrl.AbsolutePath)
                throw InvalidData();
            return VerifiedLink(link, NumericId(Required(project, "id")), Text(project, "default_branch"), token);
        }

        var path = $"{Required(Property(project, "owner"), "alias")}/{Required(project, "alias")}";
        var canonicalLink = CiProjectLink.Resolve(Required(project, "httpTransportUrl"), CiProvider.GitFlic, link.InstanceUrl);
        if (path != link.ProjectPath || canonicalLink.WebUrl.AbsoluteUri != link.WebUrl.AbsoluteUri)
            throw InvalidData();
        return VerifiedLink(link, Uuid(Required(project, "id")), Text(project, "defaultBranch"), token);
    }

    private static CiProjectLink VerifiedLink(CiProjectLink link, string id, string? branch, string token)
    {
        if (link.IsVerified && link.ProjectId != id)
            throw InvalidData();
        return link.Verify(id, branch, token);
    }

    public async Task<IReadOnlyList<CiRef>> ListRefsAsync(CiProjectLink link, string token, CancellationToken ct)
    {
        link.RequireVerified(token);
        var root = ProjectRoute(link);
        var lab = link.Provider == CiProvider.GitLab;
        var branches = await ReadPagesAsync(link, token, root + (lab ? "/repository/branches" : "/branch"), "branchList", ct);
        var tags = await ReadPagesAsync(link, token, root + (lab ? "/repository/tags" : "/tag"), "tagList", ct);
        return branches.Select(value => new CiRef(Required(value, "name"), false))
            .Concat(tags.Select(value => new CiRef(Required(value, "name"), true))).ToArray();
    }

    public async Task<IReadOnlyList<CiPipeline>> ListPipelinesAsync(CiProjectLink link, string token, CancellationToken ct,int pages = 1)
    {
        link.RequireVerified(token);
        if (pages is < 1 or > MaxPages) throw new ArgumentOutOfRangeException(nameof(pages));
        var values = await ReadPagesAsync(link, token, PipelinesRoute(link), "restPipelineModelList", ct, pageLimit: pages);
        return values.Select(value => ParsePipeline(link, value, link.ProjectId!)).ToArray();
    }

    public async Task<CiPipeline?> GetPipelineAsync(CiProjectLink link, string token, string id, CancellationToken ct)
    {
        link.RequireVerified(token);
        var route = PipelinesRoute(link);
        if (link.Provider == CiProvider.GitLab)
        {
            id = NumericId(id);
            var value = await GetAsync(link, token, $"{route}/{id}", ct);
            var pipeline = ParsePipeline(link, value, link.ProjectId!);
            return pipeline.Id == id ? pipeline : throw InvalidData();
        }

        id = Uuid(id);
        // GitFlic's create endpoint returns a UUID, while the jobs endpoint uses the local number.
        // The documented pipeline list links those identities and includes the owning project UUID.
        await foreach (var page in PagesAsync(link, token, route, "restPipelineModelList", ct))
        {
            foreach (var value in page)
            {
                var pipeline = ParsePipeline(link, value, link.ProjectId!);
                if (pipeline.Id == id)
                    return pipeline;
            }
        }
        return null;
    }

    public async Task<IReadOnlyList<CiJob>> ListJobsAsync(CiProjectLink link, string token, CiPipeline pipeline,
        CancellationToken ct, bool includeRetried = false)
    {
        link.RequireVerified(token);
        if (pipeline.ProjectId != link.ProjectId)
            throw InvalidData();
        string localId = NumericId(pipeline.LocalId);
        var route = $"{PipelinesRoute(link)}/{localId}/jobs";
        if (includeRetried && link.Provider == CiProvider.GitLab) route += "?include_retried=true";
        var values = await ReadPagesAsync(link, token, route, "restPipelineJobModelList", ct);
        return values.Select(value => ParseJob(link, value, pipeline)).ToArray();
    }

    public async Task<string?> GetJobLogAsync(CiProjectLink link, string token, CiJob job, CancellationToken ct)
    {
        link.RequireVerified(token);
        var localId = NumericId(job.LocalId);
        var route = $"{ProjectRoute(link)}/jobs/{localId}/trace";
        if (link.Provider == CiProvider.GitFlic)
        {
            var jobRoute = $"{ProjectRoute(link)}/cicd/job/{localId}";
            var response = await GetAsync(link, token, jobRoute, ct);
            if (Uuid(Required(response, "id")) != Uuid(job.Id))
                throw InvalidData();
            var artifacts = await ReadPagesAsync(link, token, jobRoute + "/artifacts", "restPipelineJobArtifactModelList", ct);
            var logs = artifacts.Where(value => Text(value, "fileType") == "trace" &&
                Text(value, "fileName")?.EndsWith(".log", StringComparison.OrdinalIgnoreCase) == true &&
                Text(value, "jobLocalId") == localId).ToArray();
            if (logs.Length != 1)
                return null;
            route = $"{jobRoute}/artifact/{Uuid(Required(logs[0], "id"))}/download";
        }

        using var message = await SendAsync(link, token, HttpMethod.Get, route, null, ct, allowNotFound: true);
        return message.StatusCode == HttpStatusCode.NotFound ? null : await message.Content.ReadAsStringAsync(ct);
    }

    public async Task<CiPipelineLaunch> CreatePipelineAsync(CiProjectLink link, string token, CiRef reference, CancellationToken ct)
    {
        link.RequireVerified(token);
        if (string.IsNullOrWhiteSpace(reference.Name))
            throw new ArgumentException("Укажите ветку или тег.", nameof(reference));
        ct.ThrowIfCancellationRequested();
        var lab = link.Provider == CiProvider.GitLab;
        // An unqualified GitLab ref can select the wrong object when branch and tag share a name.
        var route = lab ? $"{ProjectRoute(link)}/pipeline" : $"{PipelinesRoute(link)}/start";
        var body = lab
            ? (object)new { @ref = (reference.IsTag ? "refs/tags/" : "refs/heads/") + reference.Name }
            : new { refName = reference.Name, isTag = reference.IsTag };
        try
        {
            var result = await JsonRequestAsync(link, token, HttpMethod.Post, route, body, ct);
            if (lab)
            {
                if (NumericId(Required(result, "project_id")) != link.ProjectId)
                    throw InvalidData();
                return new CiPipelineLaunch(NumericId(Required(result, "id")), false);
            }
            return new CiPipelineLaunch(Uuid(Required(result, "pipeline_uuid")), false);
        }
        catch (HttpRequestException error) when (error.StatusCode is null or HttpStatusCode.RequestTimeout ||
            (int)error.StatusCode.Value >= 500 || (int)error.StatusCode.Value is >= 300 and < 400)
        {
            return new CiPipelineLaunch(null, true);
        }
        catch (Exception error) when (error is OperationCanceledException or IOException or InvalidDataException or JsonException)
        {
            return new CiPipelineLaunch(null, true);
        }
    }

    public async Task<IReadOnlyList<GitLabRunner>> ListProjectRunnersAsync(CiProjectLink link, string token, CancellationToken ct)
    {
        RequireGitLab(link, token);
        var values = await ReadPagesAsync(link, token, $"{ProjectRoute(link)}/runners", null, ct);
        return values.Select(value => ParseRunner(value, [])).ToArray();
    }

    public async Task<GitLabRunner> GetRunnerAsync(CiProjectLink link, string token, long runnerId, CancellationToken ct)
    {
        RequireGitLab(link, token);
        await RequireAllGitLabResourcesAsync(link, token, ct);
        var assigned = await ListProjectRunnersAsync(link, token, ct);
        if (!assigned.Any(runner => runner.Id == runnerId))
            throw new InvalidOperationException("Runner не назначен проекту GitLab.");
        var details = await GetAsync(link, token, RunnerRoute(runnerId), ct);
        var ids = Property(details, "projects");
        var projects = ids.ValueKind == JsonValueKind.Array
            ? ids.EnumerateArray().Select(value => NumericId(Required(value, "id"))).Distinct().ToArray()
            : [];
        var runner = ParseRunner(details, projects);
        return runner.Id == runnerId ? runner : throw InvalidData();
    }

    public async Task<IReadOnlyList<CiJob>> ListRunnerJobsAsync(CiProjectLink link, string token, long runnerId,
        CancellationToken ct)
    {
        await RequireProjectRunnerAsync(link, token, runnerId, ct);
        var jobs = new List<CiJob>();
        foreach (var status in ActiveRunnerJobs)
        {
            var values = await ReadPagesAsync(link, token, $"{RunnerRoute(runnerId)}/jobs?status={status}&order_by=id&sort=asc", null, ct);
            jobs.AddRange(values.Select(value => ParseJob(link, value, null)));
        }
        return jobs;
    }

    public async Task SetRunnerPausedAsync(CiProjectLink link, string token, long runnerId, bool paused, CancellationToken ct)
    {
        await RequireProjectRunnerAsync(link, token, runnerId, ct);
        var updated = await JsonRequestAsync(link, token, HttpMethod.Put, RunnerRoute(runnerId), new { paused }, ct);
        if (Required(updated, "id") != runnerId.ToString(CultureInfo.InvariantCulture) || RequiredBool(updated, "paused") != paused)
            throw InvalidData();
    }

    public async Task<IReadOnlyList<CiPipeline>> ListActiveGitLabPipelinesAsync(CiProjectLink link, string token, string projectId,
        CancellationToken ct)
    {
        RequireGitLab(link, token);
        projectId = NumericId(projectId);
        if (projectId != link.ProjectId)
            await RequireAllGitLabResourcesAsync(link, token, ct);
        var pipelines = new List<CiPipeline>();
        foreach (var status in ActivePipelines)
        {
            var route = $"projects/{projectId}/pipelines?status={status}";
            foreach (var source in new[] { "", "&source=parent_pipeline" })
            {
                var values = await ReadPagesAsync(link, token, route + source, null, ct);
                pipelines.AddRange(values.Select(value => ParsePipeline(link, value, projectId)));
            }
        }
        return pipelines.DistinctBy(pipeline => pipeline.Id).ToArray();
    }

    public async Task<GitLabImageVariable> ReadImageVariableAsync(CiProjectLink link, string token, string environmentScope,
        CancellationToken ct)
    {
        RequireGitLab(link, token);
        return ParseVariable(await GetAsync(link, token, VariableRoute(link, environmentScope), ct), environmentScope);
    }

    internal async Task<(string Commit, bool Protected)> ReadGitLabRefAsync(CiProjectLink link, string token,
        CiRef reference, CancellationToken ct)
    {
        RequireGitLab(link, token);
        var type = reference.IsTag ? "tags" : "branches";
        var value = await GetAsync(link, token, $"{ProjectRoute(link)}/repository/{type}/{Escape(reference.Name)}", ct);
        var commit = Required(Property(value, "commit"), "id");
        if (Required(value, "name") != reference.Name || !Regex.IsMatch(commit, @"\A(?:[a-f0-9]{40}|[a-f0-9]{64})\z"))
            throw InvalidData();
        return (commit, RequiredBool(value, "protected"));
    }

    internal async Task<string?> ReadGitLabRepositoryFileAsync(CiProjectLink link, string token,
        string path, string commit, CancellationToken ct)
    {
        RequireGitLab(link, token);
        JsonElement value;
        try { value = await GetAsync(link, token, $"{ProjectRoute(link)}/repository/files/{Escape(path)}?ref={Escape(commit)}", ct); }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound) { return null; }
        if (Required(value, "file_path") != path || Required(value, "commit_id") != commit || Required(value, "encoding") != "base64")
            throw InvalidData();
        try { return new System.Text.UTF8Encoding(false, true).GetString(Convert.FromBase64String(Required(value, "content"))); }
        catch (Exception error) when (error is FormatException or System.Text.DecoderFallbackException)
        { throw InvalidData(); }
    }

    internal async Task<GitLabImageVariable?> ReadGitLabVariableAsync(CiProjectLink link, string token,
        string name, CancellationToken ct)
    {
        RequireGitLab(link, token);
        const string scope = "*";
        try
        {
            var value = await GetAsync(link, token,
                $"{ProjectRoute(link)}/variables/{Escape(name)}?filter%5Benvironment_scope%5D={Escape(scope)}", ct);
            return ParseVariable(value, scope, name);
        }
        catch (HttpRequestException error) when (error.StatusCode == HttpStatusCode.NotFound)
        { return null; }
    }

    public async Task<GitLabImageVariable> WriteImageVariableAsync(CiProjectLink link, string token, GitLabImageVariable previous,
        string value, CancellationToken ct)
    {
        var scope = previous.EnvironmentScope;
        if (await ReadImageVariableAsync(link, token, scope, ct) != previous)
            throw new InvalidOperationException("Переменная V8_CI_IMAGE изменилась после сверки.");
        var expected = previous with { Value = value };
        var route = VariableRoute(link, scope);
        // Optional fields are retained by GitLab. The hidden flag cannot be updated.
        _ = await JsonRequestAsync(link, token, HttpMethod.Put, route, new { value }, ct);
        var actual = await ReadImageVariableAsync(link, token, scope, ct);
        if (actual != expected)
            throw new InvalidOperationException("GitLab не подтвердил значение или атрибуты V8_CI_IMAGE.");
        return actual;
    }

    private async Task RequireProjectRunnerAsync(CiProjectLink link, string token, long runnerId,
        CancellationToken ct)
    {
        var runner = await GetRunnerAsync(link, token, runnerId, ct);
        if (runner.RunnerType != "project_type" || !runner.ProjectIds.Contains(link.ProjectId!))
            throw new InvalidOperationException("GitLab не подтвердил область обслуживания Runner.");
    }

    private async Task RequireAllGitLabResourcesAsync(CiProjectLink link, string token, CancellationToken ct)
    {
        // GitLab applies the same all-resources permission to this route and to the unfiltered
        // project/job lists of a runner. Ordinary users receive only the projects they can see.
        var response = await GetAsync(link, token, "runners/all?per_page=1", ct);
        if (response.ValueKind != JsonValueKind.Array)
            throw InvalidData();
    }

    private static GitLabRunner ParseRunner(JsonElement value, IReadOnlyList<string> projects) => new(
        long.Parse(NumericId(Required(value, "id")), CultureInfo.InvariantCulture),
        Text(value, "description") ?? "", RequiredBool(value, "paused"), Required(value, "runner_type"), projects);

    private static GitLabImageVariable ParseVariable(JsonElement value, string scope, string name = ImageVariable)
    {
        if (Required(value, "key") != name || Required(value, "environment_scope") != scope)
            throw InvalidData();
        return new GitLabImageVariable(Required(value, "value"), scope, Required(value, "variable_type"),
            RequiredBool(value, "masked"), RequiredBool(value, "protected"), RequiredBool(value, "raw"),
            Bool(value, "hidden"), Text(value, "description"));
    }

    private static CiPipeline ParsePipeline(CiProjectLink link, JsonElement value, string projectId)
    {
        var lab = link.Provider == CiProvider.GitLab;
        var actualProject = lab ? NumericId(Required(value, "project_id")) : Uuid(Required(value, "projectId"));
        if (actualProject != projectId)
            throw InvalidData();
        var id = lab ? NumericId(Required(value, "id")) : Uuid(Required(value, "id"));
        var localId = lab ? id : NumericId(Required(value, "localId"));
        var created = Text(value, lab ? "created_at" : "createdAt");
        var date = DateTimeOffset.TryParse(created, CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out var timestamp)
            ? (DateTimeOffset?)timestamp : null;
        Uri? url = null;
        if (projectId == link.ProjectId)
            url = new Uri(link.WebUrl.AbsoluteUri + (lab ? $"/-/pipelines/{id}" : $"/ci-cd/pipeline/{localId}"));
        return new CiPipeline(id, localId, projectId, Required(value, "ref"), Required(value, "status"),
            Text(value, lab ? "sha" : "commitId"), url, date)
            {DurationMs=value.TryGetProperty("duration",out var duration)&&duration.ValueKind==JsonValueKind.Number&&duration.TryGetDouble(out var seconds)&&double.IsFinite(seconds)&&seconds>=0&&seconds<=315537897599?(long?)(seconds*1000):null};
    }

    private static CiJob ParseJob(CiProjectLink link, JsonElement value, CiPipeline? pipeline)
    {
        var lab = link.Provider == CiProvider.GitLab;
        var id = lab ? NumericId(Required(value, "id")) : Uuid(Required(value, "id"));
        var localId = lab ? id : NumericId(Required(value, "localId"));
        var pipelineObject = Property(value, "pipeline");
        var runId = lab ? Text(pipelineObject, "id") : Text(value, "pipelineLocalId");
        if (pipeline is not null && (runId != pipeline.LocalId ||
            (lab && Text(pipelineObject, "project_id") != pipeline.ProjectId)))
            throw InvalidData();
        var runner = Property(value, "runner");
        var runnerName = Text(runner, "description") ?? Text(runner, "name") ?? Text(runner, "id");
        var url = pipeline is null ? null :
            new Uri(link.WebUrl.AbsoluteUri + (lab ? $"/-/jobs/{id}" : $"/ci-cd/job/{localId}"));
        return new CiJob(id, localId, pipeline?.Id ?? runId ?? "", Required(value, "name"),
            Required(value, lab ? "stage" : "stageName"), Required(value, "status"), runnerName, url)
        {
            StartedAt = Clock(value,lab ? "started_at" : "startedAt"),
            FinishedAt = Clock(value,lab ? "finished_at" : "finishedAt"),
            CreatedAt = Clock(value,lab ? "created_at" : "createdAt")
        };
    }

    private static DateTimeOffset? Clock(JsonElement value,string name) => DateTimeOffset.TryParse(Text(value,name),
        CultureInfo.InvariantCulture,DateTimeStyles.AssumeUniversal,out var clock) ? clock : null;

    private async Task<List<JsonElement>> ReadPagesAsync(CiProjectLink link, string token, string route, string? embeddedList,
        CancellationToken ct, int? pageLimit = null)
    {
        var result = new List<JsonElement>();
        await foreach (var page in PagesAsync(link, token, route, embeddedList, ct))
        {
            result.AddRange(page);
            if (pageLimit.HasValue && --pageLimit == 0)
                break;
        }
        return result;
    }

    private async IAsyncEnumerable<JsonElement[]> PagesAsync(CiProjectLink link, string token, string route, string? embeddedList,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var lab = link.Provider == CiProvider.GitLab;
        var join = route.Contains('?') ? '&' : '?';
        int start = lab ? 1 : 0;
        for (int page = start; page < start + MaxPages; page++)
        {
            var pagedRoute = $"{route}{join}{(lab ? "per_page" : "size")}={PageSize}&page={page}";
            using var response = await SendAsync(link, token, HttpMethod.Get, pagedRoute, null, ct);
            var body = await ReadJsonAsync(response, ct);
            var items = lab ? body : Property(Property(body, "_embedded"), embeddedList!);
            if (items.ValueKind != JsonValueKind.Array && (lab || items.ValueKind != JsonValueKind.Undefined))
                throw InvalidData();
            var values = items.ValueKind == JsonValueKind.Array ? items.EnumerateArray().ToArray() : [];
            bool more;
            if (lab)
            {
                if (response.Headers.TryGetValues("X-Next-Page", out var nextHeader))
                {
                    string next = nextHeader.First();
                    more = next.Length != 0;
                    if (more && next != (page + 1).ToString(CultureInfo.InvariantCulture))
                        throw InvalidData();
                }
                else
                {
                    // Use the presence of a continuation only. Requests are rebuilt from the trusted route.
                    more = response.Headers.TryGetValues("Link", out var links)
                        ? links.Any(value => Regex.IsMatch(value, ";\\s*rel=\"?next\"?(?:\\s|[,;]|$)"))
                        : values.Length == PageSize;
                }
            }
            else
            {
                var pagination = Property(body, "page");
                if (!int.TryParse(Text(pagination, "number"), out int actual) || actual != page ||
                    !int.TryParse(Text(pagination, "totalPages"), out int total) || total < 0)
                    throw InvalidData();
                more = page + 1 < total;
                if (values.Length == 0 && page < total)
                    throw InvalidData();
            }
            yield return values;
            if (!more)
                yield break;
        }
        throw new InvalidOperationException("Превышен предел пагинации API CI.");
    }

    private Task<JsonElement> GetAsync(CiProjectLink link, string token, string route, CancellationToken ct) =>
        JsonRequestAsync(link, token, HttpMethod.Get, route, null, ct);

    private async Task<JsonElement> JsonRequestAsync(CiProjectLink link, string token, HttpMethod method, string route,
        object? body, CancellationToken ct)
    {
        using var response = await SendAsync(link, token, method, route, body, ct);
        return await ReadJsonAsync(response, ct);
    }

    private static async Task<JsonElement> ReadJsonAsync(HttpResponseMessage response, CancellationToken ct)
    {
        using var document = await JsonDocument.ParseAsync(await response.Content.ReadAsStreamAsync(ct), cancellationToken: ct);
        return document.RootElement.Clone();
    }

    private async Task<HttpResponseMessage> SendAsync(CiProjectLink link, string token, HttpMethod method, string route,
        object? body, CancellationToken ct, bool allowNotFound = false)
    {
        if (string.IsNullOrWhiteSpace(token) || token.Any(char.IsWhiteSpace))
            throw new ArgumentException("Укажите токен CI.", nameof(token));
        var target = new Uri(link.ApiBase, route);
        if (!CiProjectLink.SameOrigin(link.ApiBase, target) ||
            !target.AbsolutePath.StartsWith(link.ApiBase.AbsolutePath, StringComparison.Ordinal))
            throw InvalidData();
        using var request = new HttpRequestMessage(method, target);
        if (link.Provider == CiProvider.GitLab)
            request.Headers.Add("PRIVATE-TOKEN", token);
        else
            request.Headers.Authorization = new AuthenticationHeaderValue("token", token);
        if (body is not null)
            request.Content = JsonContent.Create(body);
        var response = await http.SendAsync(request, ct);
        if (response.IsSuccessStatusCode || (allowNotFound && response.StatusCode == HttpStatusCode.NotFound))
            return response;
        var code = response.StatusCode;
        response.Dispose();
        throw new HttpRequestException($"API {link.Provider} вернул HTTP {(int)code}.", null, code);
    }

    private static void RequireGitLab(CiProjectLink link, string token)
    {
        link.RequireVerified(token);
        if (link.Provider != CiProvider.GitLab)
            throw new InvalidOperationException("Действие доступно только для GitLab.");
    }

    private static string GitFlicProject(CiProjectLink link) => "project/" + string.Join('/', link.ProjectPath.Split('/').Select(Escape));
    private static string ProjectRoute(CiProjectLink link) => link.Provider == CiProvider.GitLab
        ? $"projects/{NumericId(link.ProjectId!)}" : GitFlicProject(link);
    private static string PipelinesRoute(CiProjectLink link) => ProjectRoute(link) +
        (link.Provider == CiProvider.GitLab ? "/pipelines" : "/cicd/pipeline");
    private static string RunnerRoute(long id) => "runners/" + NumericId(id.ToString(CultureInfo.InvariantCulture));
    private static string VariableRoute(CiProjectLink link, string scope) =>
        $"{ProjectRoute(link)}/variables/{ImageVariable}?filter%5Benvironment_scope%5D={Escape(scope)}";
    private static string Escape(string value) => Uri.EscapeDataString(value);
    private static string NumericId(string value) => long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out long id) && id > 0
        ? id.ToString(CultureInfo.InvariantCulture) : throw InvalidData();
    private static string Uuid(string value) => Guid.TryParseExact(value, "D", out Guid id) && id != Guid.Empty
        ? id.ToString("D") : throw InvalidData();
    private static JsonElement Property(JsonElement value, string name) =>
        value.ValueKind == JsonValueKind.Object && value.TryGetProperty(name, out var property) ? property : default;
    private static string? Text(JsonElement value, string name)
    {
        var property = Property(value, name);
        return property.ValueKind switch
        {
            JsonValueKind.String => property.GetString(),
            JsonValueKind.Number => property.GetRawText(),
            _ => null
        };
    }
    private static string Required(JsonElement value, string name) => Text(value, name) ?? throw InvalidData();
    private static bool? Bool(JsonElement value, string name) => Property(value, name).ValueKind switch
    {
        JsonValueKind.True => true,
        JsonValueKind.False => false,
        _ => null
    };
    private static bool RequiredBool(JsonElement value, string name) => Bool(value, name) ?? throw InvalidData();
    private static InvalidDataException InvalidData() => new("Ответ API CI не подтвердил запрошенные данные.");
}
