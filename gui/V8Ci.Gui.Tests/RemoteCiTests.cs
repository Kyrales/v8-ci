using System.Net;
using System.Net.Http;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteCiTests
{
    [Theory]
    [InlineData("git@ci.example.test:team/sub/project.git", CiProvider.GitLab, "https://ci.example.test/team/sub/project")]
    [InlineData("ssh://git@ci.example.test:2222/team/sub/project.git", CiProvider.GitLab, "https://ci.example.test/team/sub/project")]
    [InlineData("https://user:password@ci.example.test/team/sub/project.git", CiProvider.GitLab, "https://ci.example.test/team/sub/project")]
    [InlineData("git@gitflic.ru:user/project.git", CiProvider.GitFlic, "https://gitflic.ru/project/user/project")]
    [InlineData("https://gitflic.ru/project/user/project.git", CiProvider.GitFlic, "https://gitflic.ru/project/user/project")]
    public void GitRemoteResolvesCanonicalProject(string remote, CiProvider provider, string expected)
    {
        var link = CiProjectLink.Resolve(remote, provider);
        Assert.Equal(expected, link.WebUrl.AbsoluteUri);
        Assert.False(link.IsVerified);
    }

    [Fact]
    public async Task DifferentProjectDoesNotReuseToken()
    {
        using var http = new StubHandler(_ => Task.FromResult(Json("""
            {"id":10,"path_with_namespace":"team/project","web_url":"https://ci.example.test/team/project"}
            """)));
        using var client = new CiProviderClient(http);
        var link = await client.VerifyAsync(LabLink(), "test-token", default);
        Assert.True(link.IsVerified);
        var other = CiProjectLink.Resolve("git@ci.example.test:team/other.git", CiProvider.GitLab);
        Assert.NotEqual(link.CredentialKey, other.CredentialKey);

        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListPipelinesAsync(other, "test-token", default));
        await Assert.ThrowsAsync<InvalidOperationException>(() => client.ListPipelinesAsync(link, "other-token", default));
        Assert.Equal(1, http.RequestCount);
    }

    [Fact]
    public async Task RedirectDoesNotResendToken()
    {
        using var http = new StubHandler(_ => Task.FromResult(new HttpResponseMessage(HttpStatusCode.TemporaryRedirect)
        {
            Headers = { Location = new Uri("https://unrelated.example.test/capture") }
        }));
        using var client = new CiProviderClient(http);

        await Assert.ThrowsAsync<HttpRequestException>(() => client.VerifyAsync(LabLink(), "test-token", default));
        Assert.Equal(1, http.RequestCount);
    }

    [Fact]
    public async Task VariableWriteKeepsScopeAndAttributes()
    {
        const string previous = """
            {"key":"V8_CI_IMAGE","value":"registry/old:1","environment_scope":"prod/eu","variable_type":"env_var",
            "masked":true,"protected":true,"raw":false,"hidden":true,"description":"CI image"}
            """;
        var updated = previous.Replace("registry/old:1", "registry/new:2");
        string? write = null;
        using var http = new StubHandler(async request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/team%2Fproject"))
                return Json("""{"id":10,"path_with_namespace":"team/project","web_url":"https://ci.example.test/team/project"}""");
            Assert.Equal("filter[environment_scope]=prod/eu", Uri.UnescapeDataString(request.RequestUri.Query.TrimStart('?')));
            if (request.Method == HttpMethod.Put)
                write = await request.Content!.ReadAsStringAsync();
            return Json(write is null ? previous : updated);
        });
        using var client = new CiProviderClient(http);
        var link = await client.VerifyAsync(LabLink(), "test-token", default);
        var snapshot = await client.ReadImageVariableAsync(link, "test-token", "prod/eu", default);

        var result = await client.WriteImageVariableAsync(link, "test-token", snapshot, "registry/new:2", default);

        Assert.Equal(snapshot with { Value = "registry/new:2" }, result);
        Assert.Equal(5, http.RequestCount);
        using var payload = JsonDocument.Parse(write!);
        Assert.Equal("registry/new:2", payload.RootElement.GetProperty("value").GetString());
        Assert.False(payload.RootElement.TryGetProperty("hidden", out _));
    }

    [Fact]
    public async Task GitFlicLaunchKeepsReturnedIdentity()
    {
        const string uuid = "c5d94105-aaaa-aaaa-aaaa-f88a6e947b4e";
        using var http = new StubHandler(async request =>
        {
            Assert.Equal("api.gitflic.ru", request.RequestUri!.Host);
            Assert.Equal("token test-token", request.Headers.Authorization!.ToString());
            if (request.Method == HttpMethod.Get)
                return Json("""
                    {"id":"96c893ec-8af4-48ef-a6e2-d47ac28b4fb3","alias":"project","owner":{"alias":"user"},
                    "httpTransportUrl":"https://gitflic.ru/project/user/project.git"}
                    """);
            Assert.Equal("/project/user/project/cicd/pipeline/start", request.RequestUri.AbsolutePath);
            using var body = JsonDocument.Parse(await request.Content!.ReadAsStringAsync());
            Assert.Equal("release/test", body.RootElement.GetProperty("refName").GetString());
            Assert.True(body.RootElement.GetProperty("isTag").GetBoolean());
            return Json($$"""{"pipeline_uuid":"{{uuid}}"}""");
        });
        using var client = new CiProviderClient(http);
        var target = CiProjectLink.Resolve("git@gitflic.ru:user/project.git", CiProvider.GitFlic);
        var link = await client.VerifyAsync(target, "test-token", default);

        var result = await client.CreatePipelineAsync(link, "test-token", new CiRef("release/test", true), default);

        Assert.Equal(uuid, result.Id);
        Assert.False(result.OutcomeUnknown);
        Assert.Equal(2, http.RequestCount);
    }

    [Fact]
    public async Task LostStartResponseIsUnknownAndDoesNotRetry()
    {
        using var http = new StubHandler(request => request.Method == HttpMethod.Post
            ? throw new HttpRequestException("connection dropped")
            : Task.FromResult(Json("""{"id":10,"path_with_namespace":"team/project","web_url":"https://ci.example.test/team/project"}""")));
        using var client = new CiProviderClient(http);
        var link = await client.VerifyAsync(LabLink(), "test-token", default);

        var result = await client.CreatePipelineAsync(link, "test-token", new CiRef("main", false), default);

        Assert.True(result.OutcomeUnknown);
        Assert.Null(result.Id);
        Assert.Equal(2, http.RequestCount);
    }

    [Fact]
    public async Task ForeignProjectWithSamePipelineIdIsRejected()
    {
        using var http = new StubHandler(request => Task.FromResult(Json(
            request.RequestUri!.AbsolutePath.Contains("/pipelines/")
                ? """{"id":21,"project_id":11,"ref":"main","status":"running"}"""
                : """{"id":10,"path_with_namespace":"team/project","web_url":"https://ci.example.test/team/project"}""")));
        using var client = new CiProviderClient(http);
        var link = await client.VerifyAsync(LabLink(), "test-token", default);

        await Assert.ThrowsAsync<System.IO.InvalidDataException>(() => client.GetPipelineAsync(link, "test-token", "21", default));
    }

    [Fact]
    public async Task RunnerDetailsAloneDoNotAuthorizeGlobalDrain()
    {
        using var http = new StubHandler(request => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v4/projects/team%2Fproject" => Json("""{"id":10,"path_with_namespace":"team/project","web_url":"https://ci.example.test/team/project"}"""),
            "/api/v4/projects/10/runners" => Json("""[{"id":1,"paused":false,"runner_type":"project_type"}]"""),
            "/api/v4/projects/10" => Json("""{"id":10,"permissions":{"project_access":{"access_level":40}}}"""),
            "/api/v4/runners/1" when request.Method == HttpMethod.Get => Json("""{"id":1,"paused":false,"runner_type":"project_type","projects":[{"id":10}]}"""),
            "/api/v4/runners/all" => new HttpResponseMessage(HttpStatusCode.Forbidden),
            _ => throw new InvalidOperationException("Unexpected request")
        }));
        using var client = new CiProviderClient(http);
        var link = await client.VerifyAsync(LabLink(), "test-token", default);

        var error = await Assert.ThrowsAsync<HttpRequestException>(() => client.SetRunnerPausedAsync(link, "test-token", 1, true, default));
        Assert.Equal(HttpStatusCode.Forbidden, error.StatusCode);
    }

    [Fact]
    public async Task RunnerDrainReadsAllPagesAcrossProjects()
    {
        using var http = new StubHandler(request => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/api/v4/projects/team%2Fproject" => Json("""{"id":10,"path_with_namespace":"team/project","web_url":"https://ci.example.test/team/project"}"""),
            "/api/v4/projects/10/runners" => Json("""[{"id":1,"paused":true,"runner_type":"project_type"}]"""),
            "/api/v4/runners/1" => Json("""{"id":1,"paused":true,"runner_type":"project_type","projects":[{"id":10},{"id":11}]}"""),
            "/api/v4/runners/all" => Json("""[{"id":1}]"""),
            "/api/v4/runners/1/jobs" when request.RequestUri.Query == "?status=running&order_by=id&sort=asc&per_page=100&page=1" => Page("[]", "2"),
            "/api/v4/runners/1/jobs" when request.RequestUri.Query == "?status=running&order_by=id&sort=asc&per_page=100&page=2" =>
                Page("""[{"id":20,"name":"assemble","stage":"build","status":"running","pipeline":{"id":22,"project_id":11}}]""", ""),
            "/api/v4/runners/1/jobs" => Page("[]", ""),
            _ => throw new InvalidOperationException("Unexpected request")
        }));
        using var client = new CiProviderClient(http);
        var link = await client.VerifyAsync(LabLink(), "test-token", default);

        var job = Assert.Single(await client.ListRunnerJobsAsync(link, "test-token", 1, default));
        Assert.Equal("20", job.Id);
    }

    [Fact]
    public async Task GitFlicMatchesPipelineUuidBeforeReadingLocalJobsAndLogs()
    {
        const string pipelineId = "c5d94105-aaaa-aaaa-aaaa-f88a6e947b4e";
        const string jobId = "a550da80-aaaa-aaaa-aaaa-1698bac3e8e9";
        const string projectId = "96c893ec-8af4-48ef-a6e2-d47ac28b4fb3";
        const string artifactId = "9f887f57-ac95-4201-aa9b-0c82f866c25e";
        using var http = new StubHandler(request => Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/project/user/project" => Json($$"""
                {"id":"{{projectId}}","alias":"project","owner":{"alias":"user"},"httpTransportUrl":"https://gitflic.ru/project/user/project.git"}
                """),
            "/project/user/project/cicd/pipeline" when request.RequestUri.Query == "?size=100&page=0" => Json($$"""
                {"_embedded":{"restPipelineModelList":[{"id":"9f93a772-79b3-4d67-81f1-1649187b69d0","localId":9,"projectId":"{{projectId}}","ref":"main","status":"SUCCESS"}]},"page":{"number":0,"totalPages":2} }
                """),
            "/project/user/project/cicd/pipeline" when request.RequestUri.Query == "?size=100&page=1" => Json($$"""
                {"_embedded":{"restPipelineModelList":[{"id":"{{pipelineId}}","localId":8,"projectId":"{{projectId}}","ref":"main","status":"FAILED"}]},"page":{"number":1,"totalPages":2} }
                """),
            "/project/user/project/cicd/pipeline/8/jobs" => Json($$"""
                {"_embedded":{"restPipelineJobModelList":[{"id":"{{jobId}}","localId":3,"pipelineLocalId":8,"name":"build","stageName":"build","status":"FAILED"}]},"page":{"number":0,"totalPages":1} }
                """),
            "/project/user/project/cicd/job/3" => Json($$"""{"id":"{{jobId}}","localId":3,"pipelineLocalId":8}"""),
            "/project/user/project/cicd/job/3/artifacts" => Json($$"""
                {"_embedded":{"restPipelineJobArtifactModelList":[{"id":"{{artifactId}}","fileType":"trace","fileName":"build.log","jobLocalId":3,"downloadUrl":"https://foreign.example.test/"}]},"page":{"number":0,"totalPages":1} }
                """),
            $"/project/user/project/cicd/job/3/artifact/{artifactId}/download" => Json("build failed"),
            _ => throw new InvalidOperationException("Unexpected request")
        }));
        using var client = new CiProviderClient(http);
        var target = CiProjectLink.Resolve("git@gitflic.ru:user/project.git", CiProvider.GitFlic);
        var link = await client.VerifyAsync(target, "test-token", default);

        var pipeline = await client.GetPipelineAsync(link, "test-token", pipelineId, default);
        Assert.NotNull(pipeline);
        Assert.Equal("8", pipeline.LocalId);
        var job = Assert.Single(await client.ListJobsAsync(link, "test-token", pipeline, default));
        Assert.Equal(pipelineId, job.PipelineId);
        Assert.Equal("build failed", await client.GetJobLogAsync(link, "test-token", job, default));
    }

    [Theory]
    [InlineData(0,false)]
    [InlineData(1,true)]
    [InlineData(2,false)]
    public async Task GitFlicTraceRejectsAmbiguousLogsAndIgnoresMetadataAndForeignJobs(int traceCount,bool available)
    {
        const string projectId="96c893ec-8af4-48ef-a6e2-d47ac28b4fb3";
        const string jobId="a550da80-aaaa-aaaa-aaaa-1698bac3e8e9";
        const string artifactId="9f887f57-ac95-4201-aa9b-0c82f866c25e";
        var artifacts=new List<object>
        {
            new{id=artifactId,fileType="metadata",fileName="metadata.log",jobLocalId=3},
            new{id=artifactId,fileType="trace",fileName="foreign.log",jobLocalId=4}
        };
        for(var index=0;index<traceCount;index++) artifacts.Add(new{id=artifactId,fileType="trace",fileName="job.log",jobLocalId=3});
        using var handler=new StubHandler(request=>Task.FromResult(request.RequestUri!.AbsolutePath switch
        {
            "/project/user/project"=>Json($$"""{"id":"{{projectId}}","alias":"project","owner":{"alias":"user"},"httpTransportUrl":"https://gitflic.ru/project/user/project.git"}"""),
            "/project/user/project/cicd/job/3"=>Json($$"""{"id":"{{jobId}}","localId":3}"""),
            "/project/user/project/cicd/job/3/artifacts"=>Json(JsonSerializer.Serialize(new{_embedded=new{restPipelineJobArtifactModelList=artifacts},page=new{number=0,totalPages=1}})),
            $"/project/user/project/cicd/job/3/artifact/{artifactId}/download"=>Json("verified trace"),
            _=>throw new InvalidOperationException("Unexpected endpoint")
        }));
        using var client=new CiProviderClient(handler);
        var link=await client.VerifyAsync(CiProjectLink.Resolve("git@gitflic.ru:user/project.git",CiProvider.GitFlic),"token",default);
        var log=await client.GetJobLogAsync(link,"token",new(jobId,"3","pipeline","test","test","failed",null,null),default);
        Assert.Equal(available?"verified trace":null,log);
    }

    private static CiProjectLink LabLink() => CiProjectLink.Resolve("git@ci.example.test:team/project.git", CiProvider.GitLab);

    private static HttpResponseMessage Json(string payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(payload)
    };

    private static HttpResponseMessage Page(string payload, string next)
    {
        var result = Json(payload);
        result.Headers.Add("X-Next-Page", next);
        return result;
    }

    private sealed class StubHandler(Func<HttpRequestMessage, Task<HttpResponseMessage>> respond) : HttpMessageHandler
    {
        public int RequestCount { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestCount++;
            return respond(request);
        }
    }
}
