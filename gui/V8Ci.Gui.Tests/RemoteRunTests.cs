using System.IO;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public class RemoteRunTests
{
    [Fact]
    public void SshHistoryShowsCompletedPipelineIdsWithoutInventingProviderStatus()
    {
        var first = new RemoteRun("/srv/run","a","99","terminal","passed",[]);
        var rows = RemoteRunSource.HistoryPipelines([
            first,first with { Id = "b" },first with { PipelineId = "102" },
            first with { PipelineId = "103",Phase = "running" }
        ]);
        Assert.Equal(["102","99"],rows.Select(row => row.Id));
        Assert.All(rows,row => Assert.Equal("—",row.Status));
    }

    [Fact]
    public void RemotePathsStayInsideTrustedRoot()
    {
        const string project = "https://gitlab.example.test/group/repo";
        var path = RemoteRunSource.RelativePipelinePath(project,"425");
        Assert.Matches("^[a-f0-9]{64}/425$",path);
        Assert.Throws<ArgumentException>(() => RemoteRunSource.RelativePipelinePath(project,"../425"));
        Assert.Throws<ArgumentException>(() => RemoteRunSource.RelativePipelinePath(project + "/", "425"));
    }

    [Fact]
    public async Task RemoteListRejectsForeignProjectPathsAndSymlinkFailure()
    {
        const string project = "https://gitlab.example.test/group/repo";
        var wrong = RemoteRunSource.RelativePipelinePath("https://gitlab.example.test/group/foreign","425");
        var ssh = new FixtureSsh(new(0,"/srv/state/" + wrong + "/" + Guid.NewGuid().ToString("D"),""));
        var source = new RemoteRunSource(ssh,"/srv/state",project,"gitlab");
        Assert.Empty(await source.ListAsync("425",CancellationToken.None));
        Assert.Single(ssh.Commands);
        Assert.Contains("realpath -e",ssh.Commands[0]);
        await Assert.ThrowsAsync<IOException>(() => new RemoteRunSource(new FixtureSsh(new(42,"","")),"/srv/state",project,"gitlab").ListAsync("425",CancellationToken.None));
    }

    [Fact]
    public async Task ExistingRunWithUnreadableStateIsNotReportedAsNoRuns()
    {
        const string project="https://gitlab.example.test/group/repo";
        var path="/srv/state/"+RemoteRunSource.RelativePipelinePath(project,"425")+"/"+Guid.NewGuid().ToString("D");
        var source=new RemoteRunSource(new FixtureSsh(new(0,path,"")),"/srv/state",project,"gitlab");
        await Assert.ThrowsAsync<IOException>(()=>source.ListAsync("425",default));
    }

    [Fact]
    public async Task RemoteLogsAreBoundToTheSelectedRunAndStage()
    {
        const string project = "https://gitlab.example.test/group/repo";
        var id = Guid.NewGuid().ToString("D");
        var ssh = new FixtureSsh(new(0,"json log",""));
        var source = new RemoteRunSource(ssh,"/srv/state",project,"gitlab");
        var root = "/srv/state/" + RemoteRunSource.RelativePipelinePath(project,"425") + "/" + id;
        var run = new RemoteRun(root,id,"425","running",null,[new("v8.prepare","running",[],null)])
        { Logs = new Dictionary<string,string> { ["v8.prepare"] = "v8_prepare.log" } };
        Assert.Equal("json log",await source.ReadLogAsync(run,"v8.prepare",CancellationToken.None));
        Assert.Contains("v8_prepare.log",Assert.Single(ssh.Commands));
        await Assert.ThrowsAsync<ArgumentException>(async () => await source.ReadLogAsync(run with { Root = root + "/.." },"v8.prepare",CancellationToken.None));
        await Assert.ThrowsAsync<ArgumentException>(async () => await source.ReadLogAsync(run,"secret",CancellationToken.None));
    }

    [Fact]
    public void PrettyExecutablePlanUsesCompactRustHash()
    {
        const string compact = """{"schema_version":1,"nodes":[{"id":"v8.prepare","text":"quoted \" and space"}]}""";
        const string pretty = """
            {
              "schema_version": 1,
              "nodes": [
                {"id": "v8.prepare", "text": "quoted \" and space"}
              ]
            }
            """;
        Assert.Equal(Convert.ToHexStringLower(SHA256.HashData(Encoding.UTF8.GetBytes(compact))),RemoteRunSource.ExecutablePlanHash(pretty));
        Assert.Equal("https://gitflic.ru/rt-vt/sppr",RemoteRunSource.CanonicalProject(CiProjectLink.Resolve("git@gitflic.ru:rt-vt/sppr.git",CiProvider.GitFlic)));
    }

    [Fact]
    public void LaunchReceiptSurvivesReopeningAndGuardsDuplicateStart()
    {
        var directory = Directory.CreateTempSubdirectory().FullName;
        try
        {
            var profile = new ServerProfile { CiProvider = "GitLab", CiProjectId = "213", ProjectUrl = "https://example.test/group/project" };
            var first = new RemoteLaunchStore(directory);
            Assert.True(first.TryBegin(profile));
            var reopened = new RemoteLaunchStore(directory);
            Assert.Equal(new RemoteLaunchReceipt(null,true),reopened.Read(profile));
            Assert.False(reopened.TryBegin(profile));
            reopened.Store(profile,new RemoteLaunchReceipt("42",false));
            Assert.Equal(new RemoteLaunchReceipt("42",false),new RemoteLaunchStore(directory).Read(profile));
            Assert.Null(reopened.Read(profile with { CiProjectId = "214" }));
            Assert.True(reopened.TryBegin(profile));
            Assert.False(first.TryBegin(profile));
        }
        finally { Directory.Delete(directory,true); }
    }

    private sealed class FixtureSsh(ServerCommandResult result) : IServerSsh
    {
        public List<string> Commands { get; } = [];
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput = null,TimeSpan? timeout = null)
        { Commands.Add(command); return Task.FromResult(result); }
        public Task UploadAsync(Stream source,string remotePath,CancellationToken ct) => throw new NotSupportedException();
        public Task DownloadAsync(string remotePath,Stream target,CancellationToken ct) => throw new NotSupportedException();
    }
}
