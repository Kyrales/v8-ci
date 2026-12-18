using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class RemoteSnapshotTests
{
    [Fact]
    public async Task SharedLocalPresentationReadsRemoteResultsAndPartialLogsWithoutInventingLines()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var fixture=new Fixture { IncludeLargeAttachment = true };
            var snapshot=new RemoteRunSnapshot(fixture,Path.Combine(root,"cache"));
            var remote=fixture.Run();
            var local=await snapshot.RefreshAsync(remote,null,default);
            var observation=await new RunReader().ReadAsync(local,default);
            Assert.False(observation.IsStale);
            Assert.Equal("active",observation.StageLogs.Single(log=>log.StepId=="v8.test.yaxunit").Lifecycle);
            var reader=new RunLogViewModel();
            reader.UpdateObservation(observation);
            await reader.ReadNextPageAsync(default);
            Assert.DoesNotContain(reader.VisibleLines,line=>line.StageId=="v8.test.yaxunit");
            for(var tick=0;tick<8;tick++) local=await snapshot.RefreshAsync(remote,"v8.test.yaxunit",default);
            observation=await new RunReader().ReadAsync(local,default);
            Assert.All(observation.StageLogs,log=>Assert.Equal("completed",log.Lifecycle));
            reader.UpdateObservation(observation);
            for(var page=0;page<8;page++) await reader.ReadNextPageAsync(default);
            Assert.Single(reader.VisibleLines,line=>line.StageId=="v8.test.yaxunit");
            Assert.Equal(150001,new FileInfo(Path.Combine(local,"v8_test_yaxunit.log")).Length);

            var projectRoot=Path.Combine(root,"project"); Directory.CreateDirectory(projectRoot);
            var documents=await DocumentSet.LoadAsync(ProjectCatalog.Resolve(projectRoot),Path.Combine(projectRoot,"v8ci.yaml"),default);
            var environment=await EnvironmentWorkspace.LoadAsync(documents,Path.Combine(root,"settings"),default);
            using var display=new RunViewModel(documents,environment);
            display.RemoteArtifactLoader=snapshot.DownloadFolderAsync;
            display.RemoteDetailLoader = snapshot.DownloadDetailAsync;
            await display.ObserveRemoteAsync(local,"develop",["secret-token"],default);
            Assert.True(display.IsRemoteMode);
            Assert.False(display.InputsEditable);
            Assert.Contains("99",display.ResultTestCounts);
            Assert.Contains("Ошибка инфраструктуры",display.ResultExecutionStatus);
            Assert.Equal("develop",display.ResultBranchLabel[7..]);
            await display.ObserveRemoteAsync(local, "feature/saved", ["secret-token"], default,
                sourceLabel: "Источник: рабочая копия из ветки feature/saved");
            Assert.Equal("Источник: рабочая копия из ветки feature/saved", display.ResultBranchLabel);
            Assert.Single(display.ResultIssues);
            Assert.Contains("Публикация: artifact conflict", display.ResultFailureDescription);
            Assert.Equal(new[] { "Failed test · Expected failure" },
                await display.ReadStageDetailAsync("v8.test.yaxunit", "failed", default));
            Assert.False(File.Exists(Path.Combine(local, "results/tests/yaxunit/attempt-1/recording.mp4")));
            var testArtifacts = display.ResultArtifacts.Single(item => item.RelativePath == "results/tests/yaxunit");
            await Assert.ThrowsAsync<IOException>(() => display.GetArtifactFolderAsync(testArtifacts, default));
            Assert.True(display.HasAllureReport);
            Assert.Equal("https://reports.example.test/53",display.AllureReport!.AbsoluteUri);
            Assert.Equal(remote.Plan.Select(stage=>stage.Id),display.Stages.Select(stage=>stage.SourceId));
            display.SetRemoteConsole("\u001b[31mCLI secret-token\u001b[0m","v8_ci");
            Assert.Equal("CLI [скрыто]",Assert.Single(display.Log).Text);
            var artifact=display.ResultArtifacts.Single(item=>item.RelativePath=="results/publications/report.publish");
            var folder=await display.GetArtifactFolderAsync(artifact,default);
            Assert.True(File.Exists(Path.Combine(folder!,"result.json")));
            await File.WriteAllTextAsync(Path.Combine(folder!,"obsolete.txt"),"old result");
            var nextFolder=await display.GetArtifactFolderAsync(artifact,default);
            Assert.NotEqual(folder,nextFolder);
            Assert.False(File.Exists(Path.Combine(nextFolder!,"obsolete.txt")));
            await Assert.ThrowsAsync<IOException>(()=>snapshot.DownloadFolderAsync(observation,artifact with {RelativePath="../elsewhere"},default));
        }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public async Task MalformedMetadataAndBase64BecomeRecoverableIoErrors()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var fixture=new Fixture(); var snapshot=new RemoteRunSnapshot(fixture,root);
            var invalid=fixture.Run() with {StateJson="{\"artifacts\":{\"bad\":{}}}"};
            await Assert.ThrowsAsync<IOException>(()=>snapshot.RefreshAsync(invalid,null,default));
            fixture.InvalidBase64=true;
            await Assert.ThrowsAsync<IOException>(()=>snapshot.RefreshAsync(fixture.Run(),null,default));
        }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public async Task RewrittenLogWithSameLengthResetsCachedCursor()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var fixture=new Fixture();var snapshot=new RemoteRunSnapshot(fixture,root);
            var local=await snapshot.RefreshAsync(fixture.Run(),"v8.prepare",default);
            Assert.Equal("line\n",await File.ReadAllTextAsync(Path.Combine(local,"v8_prepare.log")));
            fixture.RewriteLogs=true;
            await snapshot.RefreshAsync(fixture.Run(),"v8.prepare",default);
            Assert.True(snapshot.LogsReset);
            await snapshot.RefreshAsync(fixture.Run(),"v8.prepare",default);
            Assert.Equal("else\n",await File.ReadAllTextAsync(Path.Combine(local,"v8_prepare.log")));
        }
        finally {Directory.Delete(root,true);}
    }

    [Fact]
    public async Task FixedSelectedStageDoesNotStarveAnyOfEightBackgroundLogsAndCfCanBeDownloaded()
    {
        var root=Directory.CreateTempSubdirectory().FullName;
        try
        {
            var fixture=new Fixture(8){IncludeCf=true};var snapshot=new RemoteRunSnapshot(fixture,root);
            var local="";
            for(var tick=0;tick<8;tick++) local=await snapshot.RefreshAsync(fixture.Run(),"v8.prepare",default);
            var observation=await new RunReader().ReadAsync(local,default);
            Assert.False(observation.IsStale);
            Assert.Equal(8,observation.StageLogs.Count);
            foreach(var log in observation.StageLogs)
            {
                Assert.Equal("completed",log.Lifecycle);
                Assert.True(File.Exists(Path.Combine(local,log.RelativePath)));
            }
            var folder=await snapshot.DownloadFolderAsync(observation,new("CF","results",1,true,"Получить"),default);
            Assert.Equal("cf contents",await File.ReadAllTextAsync(Path.Combine(folder,"release.cf")));
            Assert.False(Directory.Exists(Path.Combine(folder,"publications")));
        }
        finally {Directory.Delete(root,true);}
    }

    internal sealed class Fixture : IServerSsh
    {
        private static readonly byte[] junit = Encoding.UTF8.GetBytes(
            """<testsuite><testcase name="Failed test"><failure message="Expected failure"/></testcase></testsuite>""");
        private readonly string[] ids;
        internal Fixture(int count=5) => ids=new[]{"v8.prepare","v8.test.yaxunit","v8.make.cf","release.publish","v8.cleanup"}
            .Concat(Enumerable.Range(0,Math.Max(0,count-5)).Select(i=>"extra."+i)).ToArray();
        private readonly byte[] report=Encoding.UTF8.GetBytes("{\"command\":\"succeeded\",\"publication\":{\"kind\":\"report\",\"result\":{\"outcome\":\"published\",\"report_url\":\"https://reports.example.test/53\"}}}");
        public bool InvalidBase64;
        public bool RewriteLogs;
        public bool IncludeCf;
        public bool IncludeLargeAttachment;
        public RemoteRun Run()
        {
            var logs=ids.ToDictionary(id=>id,id=>id.Replace('.','_')+".log");
            var plan=JsonSerializer.Serialize(new {nodes=ids.Select((id,ordinal)=>new {id,ordinal,step=new {type="built-in",kind=id},dependencies=Array.Empty<object>()})});
            var artifacts=new Dictionary<string,object>{{"report",new{relative_path="results/publications/report.publish/result.json",size=report.Length,sha256=Convert.ToHexStringLower(SHA256.HashData(report))}}};
            artifacts.Add("junit", new { relative_path = "results/tests/yaxunit/attempt-1/junit.xml", size = junit.Length,
                sha256 = Convert.ToHexStringLower(SHA256.HashData(junit)) });
            if (IncludeLargeAttachment)
                artifacts.Add("video", new { relative_path = "results/tests/yaxunit/attempt-1/recording.mp4", size = 300L * 1024 * 1024,
                    sha256 = new string('a', 64) });
            if(IncludeCf)
            {
                var cf=Encoding.UTF8.GetBytes("cf contents");
                artifacts.Add("cf",new{relative_path="results/release.cf",size=cf.Length,sha256=Convert.ToHexStringLower(SHA256.HashData(cf))});
            }
            var state=JsonSerializer.Serialize(new {version=1,lifecycle=new {phase="terminal"},terminal_exit="infra",
                states=ids.Reverse().ToDictionary(id=>id,id=>new {state=id=="release.publish"?"infra-failed":"succeeded"}),
                test_statistics=new Dictionary<string,object>{{"v8.test.yaxunit",new{total=99,passed=99,failed=0,skipped=0,errors=0}}},
                stage_logs=ids.Select((id,ordinal)=>new {id,ordinal}).ToDictionary(item=>item.id,item=>new {step_id=item.id,plan_position=item.ordinal,relative_path=logs[item.id],lifecycle="completed"}),
                errors=new[]{new{step="release.publish",code="publication.required",message="artifact conflict"}},
                artifacts});
            return new("/srv/state/53/00000000-0000-0000-0000-000000000001","00000000-0000-0000-0000-000000000001","53","terminal","infra",[])
                {StateJson=state,PlanJson=plan,Plan=CliPlan.Parse(plan),Logs=logs};
        }
        public Task<ServerCommandResult> RunAsync(string command,CancellationToken ct,string? standardInput=null,TimeSpan? timeout=null)
        {
            if(!command.Contains("dd if=",StringComparison.Ordinal)) return Task.FromResult(new ServerCommandResult(0,"",""));
            var offset=int.Parse(Regex.Match(command,@"skip=(\d+)").Groups[1].Value);
            var bytes=command.Contains("v8_test_yaxunit.log",StringComparison.Ordinal)?Encoding.UTF8.GetBytes(new string('x',150000)+"\n"):Encoding.UTF8.GetBytes(RewriteLogs?"else\n":"line\n");
            var prefix=Convert.ToHexStringLower(SHA256.HashData(bytes.Take(offset).ToArray()));
            return Task.FromResult(new ServerCommandResult(0,bytes.Length+"\n"+prefix+"\n"+(InvalidBase64?"!bad!":Convert.ToBase64String(bytes.Skip(offset).Take(131072).ToArray())),""));
        }
        public Task DownloadAsync(string path, Stream target, CancellationToken ct)
        {
            var bytes = Path.GetFileName(path) switch
            {
                "release.cf" => Encoding.UTF8.GetBytes("cf contents"),
                "junit.xml" => junit,
                "recording.mp4" => throw new InvalidOperationException("Подробности теста не должны загружать запись."),
                _ => report
            };
            return target.WriteAsync(bytes, ct).AsTask();
        }
        public Task UploadAsync(Stream source,string path,CancellationToken ct)=>throw new NotSupportedException();
    }
}
