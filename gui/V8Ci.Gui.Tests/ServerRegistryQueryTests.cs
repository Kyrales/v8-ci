using System.Diagnostics;
using System.IO;
using System.Text.Json;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerRegistryQueryTests
{
    [Theory]
    [InlineData(0, "", null)]
    [InlineData(1, "registry-http:403", 403)]
    public async Task PushProbeUsesTheServerCredentialsAndReportsDeniedWrites(int exit,string error,int? expectedStatus)
    {
        var registry=new ServerRegistry(new FakeSsh((command,input)=>
        {
            Assert.Contains("'/v2/team/image/blobs/uploads/'",command);
            Assert.Contains("'push-probe'",command);
            Assert.Contains("method='POST'",input);
            Assert.Contains("method='DELETE'",input);
            return new(exit,"[]",error);
        }),"registry.example",null,"/auth");
        if(expectedStatus is null)await registry.VerifyPushAccessAsync("team/image",default);
        else
        {
            var failure=await Assert.ThrowsAsync<ServerRegistryException>(()=>registry.VerifyPushAccessAsync("team/image",default));
            Assert.Equal(expectedStatus,failure.HttpStatus);
        }
    }

    [Fact]
    public async Task LocalRegistryNeverFallsBackToWorkingImage()
    {
        var registry = new ServerRegistry(new FakeSsh((_, _) => throw new Exception("No SSH expected")),
            "local", "registry.example/project/ci:active");
        Assert.Null(registry.RegistryHost);
        var error = await Assert.ThrowsAsync<ServerRegistryException>(() => registry.ListRepositoriesAsync(default));
        Assert.Contains("локальных", error.Message);
        await Assert.ThrowsAsync<ServerRegistryException>(() => registry.LoginAsync("user", "password", default));
        await Assert.ThrowsAsync<ServerRegistryException>(() => registry.PullAsync("project/ci:next", default));
    }

    [Fact]
    public async Task LocalRegistryKeepsWorkingImageProtectedFromRemoval()
    {
        const string reference = "registry.example/project/ci:active";
        var registry = new ServerRegistry(new FakeSsh((command, _) =>
        {
            Assert.Contains("image inspect", command);
            return new(0, """{"Id":"sha256:fixture","RepoDigests":[]}""", "");
        }), "local", reference);
        var error = await Assert.ThrowsAsync<ServerRegistryException>(() =>
            registry.RemoveAsync(reference, null, null, default));
        Assert.Contains("рабочий", error.Message);
    }

    [Theory]
    [InlineData("basic", "repositories")]
    [InlineData("helper", "repositories")]
    [InlineData("bearer", "repositories")]
    [InlineData("anonymous", "repositories")]
    [InlineData("basic", "tags")]
    [InlineData("helper", "tags")]
    [InlineData("bearer", "tags")]
    [InlineData("anonymous", "tags")]
    public async Task CatalogAndTagsUseSavedCredentialsAndPreservePagination(string mode, string field)
    {
        var script = await CaptureQuery();
        var harness = """
            import base64, contextlib, io, json, os, subprocess, sys, tempfile, types, urllib.request
            from email.message import Message
            mode = MODE
            field = FIELD
            path = '/v2/_catalog' if field == 'repositories' else '/v2/project/ci/tags/list'
            scope = 'registry:catalog:*' if field == 'repositories' else 'repository:project/ci:pull'
            basic = 'Basic ' + base64.b64encode(b'tester:fixture-secret').decode()
            requests = []
            class Response:
                def __init__(self, status, body, headers=None):
                    self.status = status
                    self.body = json.dumps(body).encode()
                    self.headers = Message()
                    for key, value in (headers or {}).items(): self.headers[key] = value
                def read(self, size): return self.body[:size]
                def __enter__(self): return self
                def __exit__(self, *args): pass
            class Opener:
                def open(self, request, timeout):
                    url, auth = request.full_url, request.get_header('Authorization')
                    requests.append((url, auth))
                    if url.startswith('https://tokens.example/'):
                        assert mode == 'bearer' and auth == basic, requests
                        assert 'scope=' + urllib.parse.quote(scope, safe='') in url, url
                        return Response(200, {'access_token':'fixture-token'})
                    if mode == 'bearer' and auth != 'Bearer fixture-token':
                        return Response(401, {}, {'WWW-Authenticate':'Bearer realm="https://tokens.example/token",service="registry.example",scope="' + scope + '"'})
                    # Anonymous reads can succeed with a filtered catalog. Login must apply even without 401.
                    expected = None if mode == 'anonymous' else ('Bearer fixture-token' if mode == 'bearer' else basic)
                    assert auth == expected, requests
                    if 'last=' in url: return Response(200, {field:['two','one']})
                    return Response(200, {field:['one']}, {'Link':'<' + path + '?n=100&last=one>; rel="next"'})
            urllib.request.build_opener = lambda *handlers: Opener()
            def helper(args, **kwargs):
                assert args == ['docker-credential-fixture','get'], args
                assert kwargs['input'] == 'registry.example\n'
                return types.SimpleNamespace(returncode=0, stdout=json.dumps({'Username':'tester','Secret':'fixture-secret'}), stderr='')
            subprocess.run = helper
            with tempfile.TemporaryDirectory() as directory:
                config = {'credHelpers':{'registry.example':'fixture'}} if mode == 'helper' else {'auths':{'registry.example':{'auth':basic[6:]}}}
                if mode == 'anonymous': config = {}
                with open(os.path.join(directory,'config.json'),'w') as f: json.dump(config,f)
                sys.argv = ['query','registry.example',directory,path + '?n=100',field]
                output = io.StringIO()
                with contextlib.redirect_stdout(output): exec(SCRIPT, {})
                assert json.loads(output.getvalue()) == ['one','two'], output.getvalue()
            print('passed')
            """;
        Assert.Equal("passed", RunPython(harness.Replace("MODE", JsonSerializer.Serialize(mode))
            .Replace("FIELD", JsonSerializer.Serialize(field))
            .Replace("SCRIPT", JsonSerializer.Serialize(script))).Trim());
    }

    [Theory]
    [InlineData("https://other.example/v2/_catalog?n=100")]
    [InlineData("http://registry.example/v2/_catalog?n=100")]
    [InlineData("/v2/another/tags/list?n=100")]
    public async Task PaginationNeverSendsCredentialsOutsideOriginalHttpsEndpoint(string next)
    {
        var script = await CaptureQuery();
        var harness = """
            import contextlib, io, json, os, sys, tempfile, urllib.request
            from email.message import Message
            requests = []
            class Response:
                status = 200
                headers = Message()
                headers['Link'] = '<' + NEXT + '>; rel="next"'
                def read(self, size): return b'{"repositories":["project/one"]}'
                def __enter__(self): return self
                def __exit__(self,*args): pass
            class Opener:
                def open(self,request,timeout):
                    requests.append(request.full_url)
                    assert len(requests)==1, requests
                    return Response()
            urllib.request.build_opener=lambda *handlers: Opener()
            with tempfile.TemporaryDirectory() as directory:
                sys.argv=['query','registry.example',directory,'/v2/_catalog?n=100','repositories']
                errors=io.StringIO()
                with contextlib.redirect_stderr(errors):
                    try: exec(SCRIPT,{})
                    except SystemExit as e: assert e.code==1
                    else: raise AssertionError('unsafe Link accepted')
                assert errors.getvalue().strip()=='registry-query', errors.getvalue()
            print('passed')
            """;
        Assert.Equal("passed", RunPython(harness.Replace("NEXT", JsonSerializer.Serialize(next))
            .Replace("SCRIPT", JsonSerializer.Serialize(script))).Trim());
    }

    private static async Task<string> CaptureQuery()
    {
        string? script = null;
        await new ServerRegistry(new FakeSsh((_, input) =>
        {
            script = input;
            return new(0, "[]", "");
        }), "registry.example", null).ListRepositoriesAsync(default);
        return script!;
    }

    private static string RunPython(string script)
    {
        using var process = Process.Start(new ProcessStartInfo("python", "-")
        {
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false
        })!;
        process.StandardInput.Write(script);
        process.StandardInput.Close();
        var output = process.StandardOutput.ReadToEnd();
        var error = process.StandardError.ReadToEnd();
        Assert.True(process.WaitForExit(30000), "Python test timed out");
        Assert.True(process.ExitCode == 0, error);
        return output;
    }

    private sealed class FakeSsh(Func<string, string?, ServerCommandResult> run) : IServerSsh
    {
        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct, string? standardInput = null,
            TimeSpan? timeout = null) => Task.FromResult(run(command, standardInput));
        public Task UploadAsync(Stream source, string path, CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string path, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
