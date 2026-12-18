using System.IO;
using System.Net;
using System.Net.Http;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class GitLabReportFailureTests
{
    private const string Stage = "report.publish";
    private const string Trace = "v8-ci: requested shared lock root /srv/v8-ci-gitlab/locks cannot be resolved: incompatible permissions for inspect shared lock root at /srv/v8-ci-gitlab/locks: shared lock directory must not grant permissions to others (got 0755)";
    private const string State = """
        {"version":1,"lifecycle":{"phase":"terminal"},"terminal_exit":"infra",
         "states":{"report.publish":{"state":"pending"},"v8.cleanup":{"state":"succeeded"}},"errors":[],
         "stage_logs":{"report.publish":{"step_id":"report.publish","plan_position":0,"relative_path":"report_publish.log","lifecycle":"active"}}}
        """;
    private const string Plan = """
        {"nodes":[{"id":"report.publish","ordinal":0,"step":{"type":"built-in","kind":"report.publish"},"dependencies":[]},
                  {"id":"v8.cleanup","ordinal":1,"step":{"type":"built-in","kind":"v8.cleanup"},"dependencies":[]}]}
        """;

    [Fact]
    public async Task Pipeline59ProjectsCauseOntoAllureCardAndResultsWithoutChangingSavedState()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var project = Path.Combine(root, "project");
            Directory.CreateDirectory(project);
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(project), Path.Combine(project, "v8ci.yaml"), default);
            var environment = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "settings"), default);
            using var model = new RunViewModel(documents, environment);
            var run = PendingReport();
            Assert.True(GitLabReportFailure.CanSupplement(run));
            await File.WriteAllTextAsync(Path.Combine(root, "run.json"), run.StateJson);
            await File.WriteAllTextAsync(Path.Combine(root, "plan.json"), run.PlanJson);
            await File.WriteAllTextAsync(Path.Combine(root, "report_publish.log"), "");

            var reason = GitLabReportFailure.Describe(Trace, "test-token");
            await model.ObserveRemoteAsync(root, "develop", [], default, reportFailure: reason);
            var report = Assert.Single(model.Stages, item => item.Id == Stage);
            Assert.Equal("infra-failed", report.State);
            Assert.Contains(reason, report.DetailsText);
            Assert.Contains(reason, model.ResultFailureDescription);
            Assert.Equal(reason, Assert.Single(model.ResultIssues).Message);
            Assert.Equal("succeeded", Assert.Single(model.Stages, item => item.Id == "v8.cleanup").State);
            Assert.Equal(State, await File.ReadAllTextAsync(Path.Combine(root, "run.json")));

            await model.ObserveRemoteAsync(root, "develop", [], default);
            Assert.Equal("waiting", Assert.Single(model.Stages, item => item.Id == Stage).State);
            Assert.Empty(model.ResultIssues);
        }
        finally { Directory.Delete(root, true); }
    }

    [Theory]
    [InlineData("\"attempt_history\":{\"report.publish\":[{}]}")]
    [InlineData("\"artifacts\":{\"report\":{\"relative_path\":\"results/publications/report.publish/result.json\"}}")]
    [InlineData("\"errors\":[{\"step\":\"report.publish\",\"code\":\"publication.failed\",\"message\":\"saved cause\"}]")]
    [InlineData("\"stage_logs\":{\"report.publish\":{\"started_unix_ms\":10}}")]
    public void SavedPublicationEvidenceTakesPrecedence(string evidence)
    {
        var run = PendingReport() with { StateJson = "{" + evidence + "}" };
        Assert.False(GitLabReportFailure.CanSupplement(run));
        Assert.False(GitLabReportFailure.CanSupplement(PendingReport() with { Stages = [new(Stage, "succeeded", [], null)] }));
    }

    [Fact]
    public void RetriedFailureUsesLatestTraceAndKeepsOriginalPlaceAmongFailedJobs()
    {
        var build = Job("1", "v8_ci", "success", 1);
        var report = Job("2", "report_publish", "failed", 2);
        var release = Job("3", "release_develop", "failed", 3);
        var notify = Job("4", "notify_send_develop", "failed", 4);
        var cleanup = Job("5", "cleanup_develop", "failed", 5);
        var retry = Job("6", "report_publish", "failed", 6);
        Assert.Equal(report, GitLabReportFailure.FirstFailedReportJob([cleanup, release, report, build, notify]));
        Assert.Equal(retry, GitLabReportFailure.FirstFailedReportJob([retry, cleanup, release, report, build, notify]));
        Assert.DoesNotContain(report, GitLabReportFailure.CurrentJobs([release, retry, report, build]));
        Assert.Null(GitLabReportFailure.FirstFailedReportJob([report, release, retry with { Status = "success" }]));
        Assert.Null(GitLabReportFailure.FirstFailedReportJob([report, release, retry with { Status = "running" }]));
        Assert.Null(GitLabReportFailure.FirstFailedReportJob([build with { Status = "failed" }, report, release]));
    }

    [Fact]
    public void DescriptionExposesKnownCauseAndOctalModeWithoutRawTrace()
    {
        var trace = "SECRET_VARIABLE=secret-value\r\n\u001b[31m" + Trace.Replace("/locks", "/secret-value") + "\u001b[0m\r\n";
        var reason = GitLabReportFailure.Describe(trace, "test-token");
        Assert.Contains("Публикация Allure не началась", reason);
        Assert.Contains("режим 0755", reason);
        Assert.DoesNotContain("secret-value", reason);
        Assert.DoesNotContain("/srv/", reason);
        Assert.Contains("режим 0777", GitLabReportFailure.Describe(trace.Replace("0755", "0777"), "test-token"));
        Assert.DoesNotContain("0755", GitLabReportFailure.Describe(trace, "0755"));
        Assert.Contains("недоступен", GitLabReportFailure.Describe(null, "test-token"));
        Assert.DoesNotContain("secret-value", GitLabReportFailure.Describe("failure: secret-value", "test-token"));
    }

    [Fact]
    public async Task GitLabJobsRequestIncludesRetriedAttemptsAcrossPages()
    {
        var link = CiProjectLink.Resolve("https://gitlab.example.test/team/project", CiProvider.GitLab).Verify("1", "develop", "test-token");
        var pipeline = new CiPipeline("59", "59", "1", "develop", "failed", null, null, null);
        using var client = new CiProviderClient(new JobPages());
        var jobs = await client.ListJobsAsync(link, "test-token", pipeline, default, includeRetried: true);
        Assert.Equal(["7", "6"], jobs.Select(job => job.Id));
        Assert.NotNull(jobs[0].FinishedAt);
        Assert.Equal("7", GitLabReportFailure.FirstFailedReportJob(jobs)?.Id);
    }

    private static CiJob Job(string id, string name, string status, int second) =>
        new(id, id, "59", name, name, status, null, null)
        { StartedAt = DateTimeOffset.UnixEpoch, FinishedAt = DateTimeOffset.UnixEpoch.AddSeconds(second) };

    private static RemoteRun PendingReport() => new("/srv/state/59/run", "run", "59", "terminal", "infra",
        [new(Stage, "pending", [], null), new("v8.cleanup", "succeeded", [], null)])
    {
        StateJson = State, PlanJson = Plan, Plan = CliPlan.Parse(Plan),
        Logs = new Dictionary<string, string> { [Stage] = "report_publish.log" }
    };

    private sealed class JobPages : HttpMessageHandler
    {
        private int page;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            page++;
            var uri = Assert.IsType<Uri>(request.RequestUri);
            Assert.Equal("/api/v4/projects/1/pipelines/59/jobs", uri.AbsolutePath);
            Assert.Equal($"?include_retried=true&per_page=100&page={page}", uri.Query);
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($$"""
                    [{"id":{{8 - page}},"name":"report_publish","stage":"report","status":"failed",
                      "pipeline":{"id":59,"project_id":1},"finished_at":"2026-12-18T10:00:00Z"}]
                    """)
            };
            response.Headers.TryAddWithoutValidation("X-Next-Page", page == 1 ? "2" : "");
            return Task.FromResult(response);
        }
    }
}
