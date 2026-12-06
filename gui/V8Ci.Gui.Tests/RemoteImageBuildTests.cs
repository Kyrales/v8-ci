using System.IO;
using System.Security.Cryptography;
using System.Text;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class RemoteImageBuildTests
{
    [Theory]
    [InlineData(44, false, true)]
    [InlineData(45, false, false)]
    [InlineData(44, true, false)]
    public async Task StartingNewBuildClearsOnlyConfirmedMissingAndIdleOperation(int statusExit, bool preparing, bool clears)
    {
        var id=Guid.NewGuid();
        var profile=new ServerProfile {ImageOperationId=id,PendingImageInputs=new()};
        var ssh=new FixtureSsh { StatusReadExit=statusExit };
        using var preparation=preparing?V8Ci.Gui.Views.ServersView.AcquireServerBuildPreparation(id):null;
        var cleared=false;
        Task<ServerProfile> Reset() => V8Ci.Gui.Views.ServersView.ResetServerBuildAsync(profile,ssh,id,default,()=>
        {
            cleared=true;
            return profile with {ImageOperationId=null,PendingImageInputs=null};
        });
        if(clears)
        {
            var result=await Reset();
            Assert.Null(result.ImageOperationId);
            Assert.Null(result.PendingImageInputs);
        }
        else await Assert.ThrowsAsync<IOException>(Reset);
        Assert.Equal(clears,cleared);
        if(preparing)Assert.Empty(ssh.Commands);
    }

    [Theory]
    [InlineData(RegistryPublicationStatus.Published,true)]
    [InlineData(RegistryPublicationStatus.Warning,false)]
    [InlineData(RegistryPublicationStatus.Unconfirmed,false)]
    public void ExplicitPublicationResultControlsActivationEvenWithALegacyDigest(RegistryPublicationStatus status,bool eligible)
    {
        var digest="sha256:"+new string('a',64);
        var legacy=new RemoteImageBuildState(Operation,"succeeded","complete","registry.example/ci:tag",
            digest,digest,null,null,"",true);
        Assert.True(legacy.IsActivationEligible);
        var current=legacy with{Publication=new(status,digest)};
        Assert.Equal(eligible,current.IsActivationEligible);
        Assert.Equal(eligible?digest:null,current.PublishedDigest);
    }

    [Theory]
    [InlineData("warning", RegistryPublicationStatus.Warning)]
    [InlineData("unconfirmed", RegistryPublicationStatus.Unconfirmed)]
    [InlineData("published sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", RegistryPublicationStatus.Published)]
    public async Task ReopeningPublicationOnlyReadsItsReceipt(string receipt, RegistryPublicationStatus expected)
    {
        var ssh = new FixtureSsh { PublicationReceipt = receipt };
        var reopened = new ServerImageBuild(ssh, Profile);
        var result = await reopened.ReadPublicationAsync(Operation, default);
        Assert.Equal(expected, result!.Status);
        Assert.Single(ssh.Commands,command=>!command.Command.StartsWith("# v8-ci-operation-path",StringComparison.Ordinal));
        Assert.DoesNotContain(ssh.Commands, command => command.Command == "bash -s" ||
            command.Command.Contains("docker push", StringComparison.Ordinal));
        Assert.Empty(ssh.Uploads);
    }

    [Fact]
    public async Task PublicationReadTimeoutIsUnconfirmed()
    {
        var builder=new ServerImageBuild(new FixtureSsh{PublicationReadTimeout=true},Profile);
        var result=await builder.ReadPublicationAsync(Operation,default);
        Assert.Equal(RegistryPublicationStatus.Unconfirmed,result!.Status);
    }

    [Theory]
    [InlineData(44, true)]
    [InlineData(45, false)]
    public async Task OnlyAnAbsentPublicationReceiptCanBeRetried(int exit, bool absent)
    {
        var builder=new ServerImageBuild(new FixtureSsh{PublicationReadExit=exit},Profile);
        var result=await builder.ReadPublicationAsync(Operation,default);
        if(absent)Assert.Null(result);
        else Assert.Equal(RegistryPublicationStatus.Unconfirmed,result?.Status);
    }

    [Theory]
    [InlineData("warning",RegistryPublicationStatus.Warning)]
    [InlineData("unconfirmed",RegistryPublicationStatus.Unconfirmed)]
    public async Task PublicationFailurePreservesVerifiedBuild(string receipt,RegistryPublicationStatus expected)
    {
        var ssh=new FixtureSsh{PublicationReceipt=receipt};
        var builder=new ServerImageBuild(ssh,Profile);
        var inputs=Inputs() with{TargetRepository="registry.example/ci",UpdateRegistry=true,RegistryDockerConfigDirectory="/auth",RegistryDockerEngineId="expected-engine"};
        var reference=builder.Preview(Operation,inputs).Reference;
        var state=new RemoteImageBuildState(Operation,"succeeded","complete",reference,
            "sha256:"+new string('a',64),null,null,"0.1.0","",true);
        var publication=await builder.PublishFinalizedAsync(state,inputs,default);
        Assert.Equal(expected,publication.Status);
        Assert.True(state.Verified);
        Assert.Equal("succeeded",state.Status);
        var script=ssh.Commands.Single(item=>item.Command=="bash -s").Input!;
        Assert.Contains("docker --config '/auth' push",script);
        Assert.Contains("info --format '{{.ID}}'",script);
        Assert.Contains("'expected-engine'",script);
        Assert.DoesNotContain("image rm",script);
        Assert.DoesNotContain("docker_cmd tag",script);
        Assert.Contains("if [[ -e \"$op/publication\" ]]; then exit 0; fi",script);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void ExplicitPublicationDoesNotCouplePushToFinalTagPromotion(bool publish)
    {
        var inputs=Inputs() with{TargetRepository="registry.example/ci",UpdateRegistry=publish};
        var plan=new ServerImageBuild(new FixtureSsh(),Profile).Preview(Operation,inputs);
        Assert.False(plan.RequiresPush);
        Assert.Equal(publish,plan.PublishAfterBuild);
        Assert.Equal(publish,plan.IsActivationEligible);
        var legacy=new ServerImageBuild(new FixtureSsh(),Profile).Preview(Operation,inputs with{UpdateRegistry=null});
        Assert.True(legacy.RequiresPush);
    }

    private static readonly Guid Operation = Guid.Parse("41eec743-44ce-461d-8b79-12a95b080b26");
    private static readonly ServerProfile Profile = new() { Host = "build.example" };

    [Fact]
    public void ImageInputsKeepAgreedSharedStorageRootIndependentOfRuntimeStateRoot()
    {
        var plan=new ServerImageBuild(new FixtureSsh(),Profile with {StateRoot="/srv/custom-ci"}).Preview(Operation,Inputs());
        Assert.StartsWith("/srv/v8-ci/inputs/",plan.BasePath);
        Assert.StartsWith("/srv/v8-ci/inputs/",plan.PlatformPath);
    }

    [Fact]
    public async Task LowDiskSpaceStopsBeforeCreatingOperationOrUploadingFiles()
    {
        using var source = new LocalInputs();
        var ssh = new FixtureSsh { AvailableBytes = 9L << 30 };
        var error = await Assert.ThrowsAsync<IOException>(() => Builder(ssh).BuildAsync(Operation, source.Inputs, null, default));
        Assert.Contains("Недостаточно места", error.Message);
        Assert.Contains("/srv", error.Message);
        Assert.Empty(ssh.Uploads);
        Assert.DoesNotContain(ssh.Commands, item => item.Command.Contains("mkdir -m 700"));
    }

    [Fact]
    public async Task SavedDistributionsAreFoundBeforeSeparateSpaceFailureIncludingRunner()
    {
        var ssh=new FixtureSsh{AvailableBytes=9L<<30};
        var builder=Builder(ssh);var inputs=Inputs() with{Edt=new("C:/source/edt.tar.gz")};
        var saved=builder.Preview(Operation,inputs).Promote(inputs);
        Assert.Empty(await builder.VerifyInputsAsync(saved,default));
        Assert.Contains(ssh.Commands,value=>value.Command.Contains(saved.RunnerServerPath!,StringComparison.Ordinal));
        var error=await Assert.ThrowsAsync<IOException>(()=>builder.EnsureStorageAsync(saved,default));
        Assert.Contains("Сохранённые дистрибутивы найдены",error.Message);
        Assert.Contains("контексте сборки",error.Message);
        Assert.Empty(ssh.Uploads);
        ssh.MissingPath=saved.RunnerServerPath;
        var missing=await builder.VerifyInputsAsync(saved,default);
        Assert.Equal(saved.RunnerServerPath,Assert.Single(missing));
    }
    [Fact]
    public void RepeatedStorageBudgetRetainsFullReplacementContextAndChangedSeedReserve()
    {
        var budget=ServerImageBuild.EstimateRepeatedStorageBytes(6L<<30,10L<<30,256L<<20,200L<<20);
        Assert.Equal((28L<<30)+(1280L<<20)+(1000L<<20),budget);
        Assert.True(budget<32L<<30);
    }
    [Theory]
    [InlineData(true,true)]
    [InlineData(false,false)]
    public async Task RepeatedBuildUsesMeasuredInstalledImageOnlyWhenComponentsMatch(bool match,bool succeeds)
    {
        var reference="local/project:old";
        var profile=Profile with{ImageRepository="project",LastBuiltImage=reference};
        var ssh=new FixtureSsh{AvailableBytes=31L<<30,StoredBytes=2L<<30,ImageMetadata=System.Text.Json.JsonSerializer.Serialize(new
        {
            Id="sha256:"+new string('a',64),Size=10L<<30,Os="linux",Architecture="amd64",
            Labels=new Dictionary<string,string>{{"onec.version",match?"8.5.1.1621":"8.5.0.1"},{"edt.version","2026.2.2"},{"v8-ci.runtime","embedded-musl"}}
        })};
        var builder=new ServerImageBuild(ssh,profile);
        var inputs=Inputs() with{PlatformVersion="8.5.1.1621",EdtVersion="2026.2.2",Edt=new("C:/edt.tar.gz")};
        var saved=builder.Preview(Operation,inputs).Promote(inputs);
        if(succeeds)
        {
            var budget=await builder.EnsureStorageAsync(saved,default);
            Assert.True(budget.RepeatedBuild);Assert.True(budget.RequiredBytes<31L<<30);
        }
        else await Assert.ThrowsAsync<IOException>(()=>builder.EnsureStorageAsync(saved,default));
        Assert.Empty(ssh.Uploads);
    }
    [Theory]
    [InlineData("malformed")]
    [InlineData("architecture")]
    [InlineData("runtime")]
    [InlineData("edt")]
    [InlineData("size")]
    [InlineData("list-missing")]
    public async Task UnconfirmedInstalledImageKeepsColdBudget(string failure)
    {
        var row=new System.Text.Json.Nodes.JsonObject
        {
            ["Id"]="sha256:"+new string('a',64),["Size"]=10L<<30,["Os"]="linux",["Architecture"]="amd64",
            ["Labels"]=new System.Text.Json.Nodes.JsonObject{{"onec.version","8.5.1.1621"},{"edt.version","2026.2.2"},{"v8-ci.runtime","embedded-musl"}}
        };
        if(failure=="architecture")row["Architecture"]="arm64";
        if(failure=="size")row["Size"]=0;
        if(failure=="runtime")row["Labels"]!["v8-ci.runtime"]="unknown";
        if(failure=="edt")row["Labels"]!["edt.version"]="2025.1";
        var ssh=new FixtureSsh{AvailableBytes=31L<<30,ImageListMissing=failure=="list-missing",ImageMetadata=failure=="malformed"?"bad json":row.ToJsonString()};
        var builder=new ServerImageBuild(ssh,Profile with{ImageRepository="project",LastBuiltImage="local/project:old"});
        var inputs=Inputs() with{PlatformVersion="8.5.1.1621",EdtVersion="2026.2.2",Edt=new("C:/edt.tar.gz")};
        var saved=builder.Preview(Operation,inputs).Promote(inputs);
        var error=await Assert.ThrowsAsync<IOException>(()=>builder.EnsureStorageAsync(saved,default));
        Assert.Contains("полной сборки",error.Message);Assert.Empty(ssh.Uploads);
    }
    [Fact]
    public void StorageBudgetIncludesUnpackedDistributionsAndBuildkitLayers()
    {
        Assert.Equal(40L << 30, ServerImageBuild.EstimateStorageBytes(6L << 30, true));
        Assert.Equal(60L << 30, ServerImageBuild.EstimateStorageBytes(10L << 30, true));
        Assert.Equal(20L << 30, ServerImageBuild.EstimateStorageBytes(1L << 30, false));
    }
    private static RemoteImageInputs Inputs(RemoteBaseFormat format = RemoteBaseFormat.Dump) => new()
    {
        BaseFormat = format,
        Base = new(format == RemoteBaseFormat.Dump ? @"C:\source\seed.dt" : @"C:\source\1Cv8.1CD"),
        Platform = new(@"C:\source\platform.run")
    };

    [Theory]
    [InlineData(RemoteBaseFormat.Dump, "seed.dt")]
    [InlineData(RemoteBaseFormat.File, "1Cv8.1CD")]
    public void BaseFormatsMapToExpectedPaths(RemoteBaseFormat format, string file)
    {
        var plan = new ServerImageBuild(new FixtureSsh(), Profile).Preview(Operation, Inputs(format));

        Assert.StartsWith("/srv/v8-ci/", plan.BasePath);
        Assert.EndsWith("/" + file, plan.BasePath);
        Assert.StartsWith("/srv/v8-ci/inputs/", plan.PlatformPath);
        Assert.True(plan.PlatformPath.Length < 110);
        Assert.Null(plan.EdtPath);
        Assert.False(plan.RequiresPush);
    }

    [Fact]
    public void StoredInputsSurviveProfileRenameAndKeepLegacyPaths()
    {
        var inputs = Inputs();
        var builder = new ServerImageBuild(new FixtureSsh(), Profile with { Name = "old-name" });
        var saved = builder.Preview(Operation, inputs).Promote(inputs);
        var renamed = new ServerImageBuild(new FixtureSsh(), Profile with { Name = "new-name" });
        Assert.Equal(saved.Base.ExistingServerPath,renamed.Preview(Guid.NewGuid(),saved).BasePath);
        var emptyProjectHash = Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes("")));
        var oldBase = $"/srv/v8-ci/ci-image-inputs/{Profile.Id:N}/{emptyProjectHash}/{Operation:N}/base.dt";
        var legacy = inputs with { Base = inputs.Base with { ExistingServerPath = oldBase } };
        Assert.Equal(oldBase,builder.Preview(Guid.NewGuid(),legacy).BasePath);
        Assert.Equal(saved.Base.ExistingServerPath,new ServerImageBuild(new FixtureSsh(),Profile with { Id = Guid.NewGuid() }).Preview(Operation,saved).BasePath);
    }

    [Fact]
    public void NewImageRecipeIncludesPortableProjectLabel()
    {
        var files=ServerImageBuild.GenerateRecipe(Inputs() with {ProjectName="Example project"},"0.12.0");
        Assert.Contains("LABEL v8-ci.project=\""+ProjectImages.Identity("Example project")+"\"",files["Dockerfile"]);
    }

    [Fact]
    public void WithoutEdtUsesEdtFreeRecipe()
    {
        var files = ServerImageBuild.GenerateRecipe(Inputs(), "0.12.0-beta.1");

        Assert.DoesNotContain("1cedt", files["Dockerfile"]);
        Assert.DoesNotContain("edt.tar.gz", files[".dockerignore"]);
        Assert.DoesNotContain("scripts/prune-edt-natives.sh", files.Keys);
        Assert.Contains("v8-runner 0.12.0-beta.1", files["Dockerfile"]);
        Assert.Contains("LABEL v8-ci.runtime=\"embedded-musl\"", files["Dockerfile"]);
        Assert.Contains("NH_SERVER_ADDR = ${ONEC_HASP_SERVER}", files["scripts/entrypoint.sh"]);
        Assert.Contains("NH_USE_BROADCAST = Disabled", files["scripts/entrypoint.sh"]);
    }

    [Fact]
    public async Task BuildRecoveryDoesNotRelaunchExistingOperation()
    {
        var ssh = new FixtureSsh { Existing = $"v8-ci-remote:{Operation:N}\nrunning\trunner\t-\t-\t-\t-\nrunner is compiling" };
        var result = await new ServerImageBuild(ssh, Profile).BuildAsync(Operation, Inputs(), null, CancellationToken.None);

        Assert.Equal("running", result.Status);
        Assert.Equal("runner", result.Stage);
        Assert.Equal("runner is compiling", result.Log);
        Assert.Single(ssh.Commands,command=>!command.Command.StartsWith("# v8-ci-operation-path",StringComparison.Ordinal));
        Assert.Empty(ssh.Uploads);
    }

    [Fact]
    public async Task BuildUsesSshWithoutLocalDocker()
    {
        using var source = new LocalInputs();
        var ssh = new FixtureSsh();
        var builder = Builder(ssh);
        var inputs = source.Inputs with
        {
            Base = new(source.Inputs.Base.LocalPath.Replace('\\', '/')),
            Platform = new(source.Inputs.Platform.LocalPath.Replace('\\', '/'))
        };
        var result = await builder.BuildAsync(Operation, inputs, null, CancellationToken.None);

        Assert.Equal("running", result.Status);
        Assert.Contains(ssh.Uploads, item => item.Contents == "runtime");
        Assert.EndsWith("/context/inputs/base.dt", Assert.Single(ssh.Uploads, item => item.Contents == "base contents").Path);
        Assert.EndsWith("/context/inputs/platform.run", Assert.Single(ssh.Uploads, item => item.Contents == "platform contents").Path);
        var script = Assert.Single(ssh.Uploads, item => item.Path.EndsWith("/build.sh")).Contents;
        Assert.DoesNotContain("git -C", script);
        Assert.DoesNotContain("buildx build", script);
        Assert.DoesNotContain("cargo", script);
        Assert.Contains(ssh.Uploads,item=>item.Contents=="runner contents");
        Assert.DoesNotContain("{{INPUT_",script);
        Assert.DoesNotContain("{{INPUTS_",script);
        Assert.Contains("/v8-runner/",script);
        Assert.Contains("/v8-runner' 700",script);
        Assert.Contains("exec 7>>\"$input_lock\"",script);
        Assert.DoesNotContain("exec 9>>\"$input_lock\"",script);
        Assert.DoesNotContain(ssh.Uploads,item=>item.Path.EndsWith("/builder/Dockerfile"));
        Assert.Contains(ssh.Commands, entry => entry.Command.Contains("nohup timeout"));
        Assert.DoesNotContain("docker_cmd push", script);
    }

    [Theory]
    [InlineData("https://gitlab.kpkrs.ru/otus/v8_ci_gitlab")]
    [InlineData("https://another.example/team/custom")]
    public async Task CustomPolicyIsTakenFromProfileWithoutProjectAddressOverrides(string projectUrl)
    {
        using var source=new LocalInputs();var ssh=new FixtureSsh();
        var profile=Profile with {CiProvider="GitLab",ProjectUrl=projectUrl,WorkingImage="registry.example/ci:active",PolicyPath="/srv/custom/policy.yaml"};
        var builder=new ServerImageBuild(ssh,profile,_=>Task.FromResult<Stream>(new MemoryStream("runtime"u8.ToArray())),FakeRunner);
        await builder.BuildAsync(Operation,source.Inputs,null,default);
        var script=ssh.Uploads.Single(item=>item.Path.EndsWith("/build.sh",StringComparison.Ordinal)).Contents;
        Assert.Contains("/srv/custom/policy.yaml",script);
        Assert.DoesNotContain("v8_ci_gitlab CI",script);
        Assert.DoesNotContain("/srv/v8-ci-gitlab/tools/v8-ci-policy.yaml",script);
        Assert.Contains("if test -f '/srv/custom/policy.yaml'",script);
        Assert.DoesNotContain("/ibcmd",script);
        Assert.DoesNotContain("\r",script);
        var bash=Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Git","bin","bash.exe");
        Assert.True(File.Exists(bash),"Regression requires the installed Git Bash syntax checker.");
        using var process=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(bash,"-n")
            {RedirectStandardInput=true,RedirectStandardError=true,UseShellExecute=false,CreateNoWindow=true})!;
        await process.StandardInput.WriteAsync(script);
        process.StandardInput.Close();
        var error=await process.StandardError.ReadToEndAsync();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,error);
    }

    [Fact]
    public async Task OnlineFileBaseVerificationUsesLicenseFreeIbCmdForAnUnprotectedBase()
    {
        using var source=new LocalInputs(RemoteBaseFormat.File);
        var ssh=new FixtureSsh();
        await Builder(ssh).BuildAsync(Operation,source.Inputs,null,default);
        var script=ssh.Uploads.Single(item=>item.Path.EndsWith("/build.sh",StringComparison.Ordinal)).Contents;
        Assert.Contains("tool=/opt/1cv8/",script);
        Assert.Contains("infobase --db-path",script);
        Assert.Contains("if grep -q",script);
        Assert.DoesNotContain("--password=",script);
    }

    [Fact]
    public async Task ExistingInputsSurviveFailedBuild()
    {
        using var source = new LocalInputs();
        var ssh = new FixtureSsh { FinalStatus = "failed" };
        var builder = Builder(ssh);
        var original = builder.Preview(Guid.NewGuid(), source.Inputs).Promote(source.Inputs);
        var replacePlatform = original with { Platform = source.Inputs.Platform };
        var result = await builder.BuildAsync(Operation, replacePlatform, null, CancellationToken.None);

        Assert.Equal("failed", result.Status);
        Assert.False(result.Verified);
        Assert.Contains(ssh.Commands, item => item.Command.Contains("cp --reflink=auto") &&
            item.Command.Contains(original.Base.ExistingServerPath!));
        Assert.DoesNotContain(ssh.Uploads, item => item.Path.EndsWith("/context/inputs/base.dt"));
        Assert.DoesNotContain(original.Base.ExistingServerPath!, ssh.Uploads.Single(item => item.Path.EndsWith("/build.sh")).Contents);
        Assert.Empty(await builder.VerifyInputsAsync(original, CancellationToken.None));
    }

    [Fact]
    public async Task FileBaseCredentialsAreSentOnlyThroughSshStdin()
    {
        const string secret = "password of the fixture";
        using var source = new LocalInputs(RemoteBaseFormat.File);
        var ssh = new FixtureSsh();
        await Builder(ssh).BuildAsync(Operation, source.Inputs with { BaseLogin = "Тест" }, secret, CancellationToken.None);

        Assert.All(ssh.Commands, item => Assert.DoesNotContain(secret, item.Command));
        Assert.All(ssh.Uploads, item => Assert.DoesNotContain(secret, item.Contents));
        Assert.Contains("/P \"" + secret + "\"", Assert.Single(ssh.Commands, item => item.Input is not null && !item.Command.StartsWith("# v8-ci-",StringComparison.Ordinal)).Input);
    }

    [Fact]
    public async Task UploadReportsEachFileAndCompletesOnlyAfterTransportReturns()
    {
        using var files=new LocalInputs();
        var progress=new TransferCapture();
        await Builder(new FixtureSsh()).BuildAsync(Operation,files.Inputs,null,default,transferProgress:progress);
        foreach(var name in new[]{"base.dt","platform.run","v8-ci","v8-runner"})
        {
            var events=progress.Values.Where(value=>value.FileName==name).ToArray();
            Assert.Equal(0,events[0].BytesRead);
            Assert.False(events[0].Completed);
            Assert.True(events[^1].Completed);
            Assert.Equal(events[^1].TotalBytes,events[^1].BytesRead);
        }
    }
    private sealed class TransferCapture : IProgress<RemoteImageTransferProgress>
    {
        internal readonly List<RemoteImageTransferProgress> Values=[];
        public void Report(RemoteImageTransferProgress value)=>Values.Add(value);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InterruptedUploadDiscardsRemoteStagingWithIndependentToken(bool cancel)
    {
        using var files=new LocalInputs();
        using var stop=new CancellationTokenSource();
        var ssh=new FixtureSsh { InterruptUpload=cancel ? () => { stop.Cancel(); stop.Token.ThrowIfCancellationRequested(); }
            : () => throw new IOException("Connection lost") };

        var error=await Record.ExceptionAsync(()=>Builder(ssh).BuildAsync(Operation,files.Inputs,null,stop.Token));

        if(cancel)Assert.IsAssignableFrom<OperationCanceledException>(error);
        else Assert.IsType<IOException>(error);
        Assert.True(ssh.DiscardedStaging);
        Assert.DoesNotContain(ssh.Commands,item=>item.Command.Contains("nohup timeout"));
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(true,false)]
    [InlineData(true,true)]
    public async Task SavedDistributionsAreClearedOnlyForAnEnabledPolicyAndMatchingImage(bool enabled,bool changed)
    {
        var ssh=new FixtureSsh{VerificationExit=changed?1:0};
        var builder=new ServerImageBuild(ssh,Profile with{DoNotStoreDistributions=enabled});
        var inputs=Inputs() with{Edt=new(@"C:\data\edt.tar.gz")};
        var plan=builder.Describe(Operation,inputs);
        var saved=plan.Promote(inputs);
        var imageId="sha256:"+new string('a',64);
        if(changed)
        {
            await Assert.ThrowsAsync<IOException>(()=>builder.RemoveStoredDistributionsAsync(saved,plan.Reference,imageId,default));
            return;
        }
        var remaining=await builder.RemoveStoredDistributionsAsync(saved,plan.Reference,imageId,default);
        Assert.Equal(saved.Base,remaining.Base);
        if(!enabled) { Assert.Equal(saved,remaining); Assert.Empty(ssh.Commands); return; }
        Assert.Null(remaining.Platform.ExistingServerPath);
        Assert.Null(remaining.Edt!.ExistingServerPath);
        Assert.Null(remaining.RunnerServerPath);
        var remove=Assert.Single(ssh.Commands).Command.Split('\n').Last();
        Assert.Contains(plan.PlatformPath,remove);
        Assert.Contains(plan.EdtPath!,remove);
        Assert.DoesNotContain(plan.BasePath,remove);
        Assert.Contains(plan.RunnerPath,remove);
    }

    [Theory]
    [InlineData("8.5.4.2072",false,RemoteBaseFormat.Dump)]
    [InlineData("8.3.27.1859",true,RemoteBaseFormat.File)]
    [InlineData("8.5.1.1522",false,RemoteBaseFormat.File)]
    public void ProjectIdentityDoesNotRestrictUserSelectedComposition(string version,bool edt,RemoteBaseFormat format)
    {
        var profile = Profile with
        {
            ProjectUrl = "https://gitlab.kpkrs.ru/otus/v8_ci_gitlab", CiProvider = "GitLab",
            WorkingImage = "registry.example/ci:active"
        };
        var builder = new ServerImageBuild(new FixtureSsh(), profile);

        var inputs=Inputs(format) with {PlatformVersion=version,Edt=edt?new(@"C:\source\edt.tar.gz"):null};
        var without = builder.Preview(Operation, inputs);
        Assert.True(without.RequiresPush);
        Assert.True(without.IsActivationEligible);
        Assert.Null(without.ActivationUnavailableReason);
        var other=new ServerImageBuild(new FixtureSsh(),profile with {ProjectUrl="https://other.example/group/project"}).Preview(Operation,inputs);
        Assert.Equal(other.Reference,without.Reference);
        var with = builder.Preview(Operation, Inputs() with { Edt = new(@"C:\source\edt.tar.gz") });
        Assert.True(with.RequiresPush);
        Assert.StartsWith("registry.example/ci:", with.Reference);
        Assert.NotEqual(profile.WorkingImage, with.Reference);
    }

    [Fact]
    public void FinalReferenceDependsOnCompositionAndCandidateDependsOnOperation()
    {
        var builder=new ServerImageBuild(new FixtureSsh(),Profile);
        var inputs=Inputs() with {Edt=new("edt.tar.gz"),EdtVersion="2026.2.2"};
        var first=builder.Preview(Guid.NewGuid(),inputs);
        var second=builder.Preview(Guid.NewGuid(),inputs);
        Assert.Equal("local/v8-ci:8.5.1.1522_2026.2.2_dt",first.Reference);
        Assert.Equal(first.Reference,second.Reference);
        Assert.NotEqual(first.CandidateReference,second.CandidateReference);
        Assert.Equal("local/v8-ci:8.5.1.1522_no-edt_1cd",builder.Preview(Guid.NewGuid(),Inputs(RemoteBaseFormat.File)).Reference);
    }

    [Theory]
    [InlineData(0, true)]
    [InlineData(1, false)]
    public async Task PublishedCandidateRequiresDockerIdAndRegistryDigest(int verificationExit, bool eligible)
    {
        var id = "sha256:" + new string('a', 64);
        var digest = "sha256:" + new string('b', 64);
        var commit = new string('c', 40);
        var ssh = new FixtureSsh
        {
            Existing = $"registry.example/ci:{Operation:N}\nsucceeded\tcomplete\t{id}\t{digest}\t{commit}\t0.12.0\n",
            VerificationExit = verificationExit
        };
        var result = await Builder(ssh).GetStatusAsync(Operation, CancellationToken.None);

        Assert.NotNull(result);
        Assert.Equal(id, result.ImageId);
        Assert.Equal(digest, result.Digest);
        Assert.Equal(eligible, result.IsActivationEligible);
        var verification = Assert.Single(ssh.Commands, item => item.Command.Contains("image inspect")).Command;
        Assert.Contains($"{id} {Operation:N}", verification);
        Assert.Contains("buildx imagetools inspect", verification);
        Assert.Contains(digest, verification);
    }

    [Theory]
    [InlineData("@v8-ci-duration:3799\nbuild log",3799)]
    [InlineData("build log",null)]
    public async Task BuildDurationSurvivesReopeningWithoutPollutingLog(string log,int? seconds)
    {
        var ssh=new FixtureSsh { Existing=$"v8-ci-remote:{Operation:N}\nfailed\timage\t-\t-\t-\t-\n{log}" };
        var result=await Builder(ssh).GetStatusAsync(Operation,CancellationToken.None);
        Assert.NotNull(result);
        Assert.Equal(seconds is {} value?TimeSpan.FromSeconds(value):(TimeSpan?)null,result.Duration);
        Assert.Equal("build log",result.Log);
    }

    private static ServerImageBuild Builder(FixtureSsh ssh) => new(ssh, Profile,
        _ => Task.FromResult<Stream>(new MemoryStream("runtime"u8.ToArray())),FakeRunner);

    private static Task<RunnerDownload> FakeRunner(RemoteImageInputs inputs,CancellationToken ct)
    {
        var path=Path.Combine(Path.GetDirectoryName(inputs.Platform.LocalPath)!,"fake-runner");
        File.WriteAllText(path,"runner contents");
        return Task.FromResult(new RunnerDownload(path,new string('a',40),"0.11.3",
            Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(path)))));
    }

    [Fact]
    public async Task KeepCurrentRunnerDoesNotInvokeDesktopDownloaderOrServerBuilder()
    {
        using var source=new LocalInputs();var ssh=new FixtureSsh();
        var builder=new ServerImageBuild(ssh,Profile,_=>Task.FromResult<Stream>(new MemoryStream("runtime"u8.ToArray())),
            (_,_)=>throw new InvalidOperationException("No HTTP for keep current"));
        var saved=builder.Preview(Operation,source.Inputs).Promote(source.Inputs);
        await builder.BuildAsync(Operation,saved,null,default);
        Assert.DoesNotContain(ssh.Uploads,item=>item.Path.EndsWith("/context/inputs/v8-runner"));
        Assert.Contains(ssh.Commands,item=>item.Command.Contains(saved.RunnerServerPath!)&&item.Command.Contains("cp --reflink=auto"));
        Assert.DoesNotContain("buildx build",ssh.Uploads.Single(item=>item.Path.EndsWith("/build.sh")).Contents);
    }

    [Theory]
    [InlineData(false,false)]
    [InlineData(false,true)]
    [InlineData(true,false)]
    public async Task OfflineBuildStagesSystemInputsOnlyWhenVerifiedSystemImageIsMissing(bool ready,bool baseReady)
    {
        using var source=new LocalInputs(RemoteBaseFormat.File);var ssh=new FixtureSsh{SystemReady=ready,BaseReady=baseReady};
        var archive=Path.Combine(Path.GetDirectoryName(source.Inputs.Platform.LocalPath)!,"base-image.tar");
        File.WriteAllText(archive,"base archive");
        var hash=Convert.ToHexStringLower(System.Security.Cryptography.SHA256.HashData(File.ReadAllBytes(archive)));
        var bundle=new OfflineImageBundle{BaseArchivePath=archive,LocalReference="local/v8-ci-offline-astra:"+new string('b',12),
            SourceManifestDigest="sha256:"+new string('c',64),BaseLayers=["sha256:"+new string('d',64)],RecipeRevision=new string('a',64),
            Files=[new("01_AstraLinux",archive,"01_AstraLinux/base-image.tar",hash,new FileInfo(archive).Length)]};
        var builder=new ServerImageBuild(ssh,Profile,_=>Task.FromResult<Stream>(new MemoryStream("runtime"u8.ToArray())),FakeRunner,
            (_,_)=>Task.FromResult(bundle),prepareScanner:(_,_,_)=>Task.FromResult<RegistryImageBundle?>(null));
        await builder.BuildAsync(Operation,source.Inputs with{ServerWithoutInternet=true,ImageFilesDirectory=@"Z:\unused-test-path"},null,default);
        var script=ssh.Uploads.Single(item=>item.Path.EndsWith("/build.sh")).Contents;
        Assert.Contains("--pull=false --network=none",script);
        Assert.Contains("V8_CI_SYSTEM_IMAGE=$system_image",script);
        Assert.Contains("tool=/opt/1cv8/",script);
        Assert.Contains("infobase --db-path",script);
        Assert.DoesNotContain("--password=",script);
        Assert.Contains("требуется доступная лицензия",script);
        Assert.Equal(!ready,ssh.Uploads.Any(item=>item.Contents=="base archive"));
        Assert.Contains(ssh.Uploads,item=>item.Contents.StartsWith("ARG V8_CI_SYSTEM_IMAGE"));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task OfflineReadySystemIsExcludedBeforeDefinitiveDiskGate(bool ready)
    {
        using var source=new LocalInputs();var ssh=new FixtureSsh{SystemReady=ready,AvailableBytes=45L<<30};
        var path=source.Inputs.Platform.LocalPath;
        var bundle=new OfflineImageBundle{LocalReference="local/v8-ci-offline-astra:"+new string('b',12),SourceManifestDigest="sha256:"+new string('c',64),
            BaseLayers=["sha256:"+new string('d',64)],RecipeRevision=new string('a',64),
            Files=[new("02_SystemPackages",path,"02_SystemPackages/platform.run",new string('e',64),20L<<30)]};
        var builder=new ServerImageBuild(ssh,Profile,_=>Task.FromResult<Stream>(new MemoryStream("runtime"u8.ToArray())),FakeRunner,(_,_)=>Task.FromResult(bundle),prepareScanner:(_,_,_)=>Task.FromResult<RegistryImageBundle?>(null));
        var inputs=source.Inputs with{ServerWithoutInternet=true,ImageFilesDirectory="unused"};
        if(ready)
        {
            await builder.BuildAsync(Operation,inputs,null,default);
            Assert.DoesNotContain(ssh.Uploads,file=>file.Path.Contains("/system/"));
        }
        else
        {
            await Assert.ThrowsAsync<IOException>(()=>builder.BuildAsync(Operation,inputs,null,default));
            Assert.Empty(ssh.Uploads);
        }
    }

    [Fact]
    public async Task NormalModeDoesNotReadOrPrepareSavedOfflineDirectory()
    {
        using var source=new LocalInputs();var ssh=new FixtureSsh();
        var folder=Path.Combine(Path.GetDirectoryName(source.Inputs.Platform.LocalPath)!,"must-not-exist");
        var builder=new ServerImageBuild(ssh,Profile,_=>Task.FromResult<Stream>(new MemoryStream("runtime"u8.ToArray())),FakeRunner,
            (_,_)=>throw new InvalidOperationException("Offline preparation is forbidden in normal mode"));
        await builder.BuildAsync(Operation,source.Inputs with{ImageFilesDirectory=folder},null,default);
        Assert.False(Directory.Exists(folder));
        Assert.DoesNotContain(ssh.Commands,item=>item.Command.StartsWith("# v8-ci-offline-probe"));
    }

    [Fact]
    public async Task RenamingSavedBaseReadsOriginalOnServerAndPublishesToTheNewName()
    {
        using var source=new LocalInputs();var ssh=new FixtureSsh();var builder=Builder(ssh);
        var saved=builder.Preview(Guid.NewGuid(),source.Inputs).Promote(source.Inputs);
        var renamed=saved with {BaseName="renamed.dt"};
        var target=builder.Preview(Operation,renamed).BasePath;
        ssh.MissingPath=target;
        Assert.NotEqual(saved.Base.ExistingServerPath,target);
        await builder.VerifyInputsAsync(renamed,default);
        var messages=new List<string>();
        await builder.BuildAsync(Operation,renamed,null,default,new Messages(messages));
        Assert.Contains(messages,message=>message=="Использование файла на сервере: base.dt");
        Assert.DoesNotContain(messages,message=>message=="Передача: base.dt");
        Assert.Contains(ssh.Commands,item=>item.Command.Contains("cp --reflink=auto") && item.Command.Contains(saved.Base.ExistingServerPath!));
        Assert.DoesNotContain(ssh.Commands,item=>item.Command.Contains("stat -c %s") && item.Command.Contains(target));
        Assert.DoesNotContain(ssh.Uploads,item=>item.Contents=="base contents");
        var script=ssh.Uploads.Single(item=>item.Path.EndsWith("/build.sh",StringComparison.Ordinal)).Contents;
        Assert.Contains("promote 'context/inputs/base.dt' '"+target+"'",script);
        Assert.DoesNotContain(saved.Base.ExistingServerPath!,script);
        var promoted=builder.Preview(Operation,renamed).Promote(renamed);
        Assert.Equal(target,promoted.Base.ExistingServerPath);Assert.NotNull(promoted.Base.StorageScope);
    }

    [Theory]
    [InlineData(RemoteBaseFormat.Dump, false)]
    [InlineData(RemoteBaseFormat.Dump, true)]
    [InlineData(RemoteBaseFormat.File, false)]
    [InlineData(RemoteBaseFormat.File, true)]
    public async Task LocalBaseReusesEqualServerBytesOtherwiseUploadsToRetainedPath(RemoteBaseFormat format, bool equal)
    {
        using var source=new LocalInputs(format);
        var ssh=new FixtureSsh { BaseReuseExit=equal?0:44 };
        var builder=Builder(ssh);
        var seed=format==RemoteBaseFormat.Dump?"base.dt":"1Cv8.1CD";
        var original=builder.Preview(Operation,source.Inputs);
        var path="/srv/v8-ci/inputs/previous-project/base/"+(format==RemoteBaseFormat.Dump?"base.dt":"ib/1Cv8.1CD");
        var inputs=source.Inputs with{BaseUploadTarget=new(path,original.StorageScope)};
        var plan=builder.Preview(Operation,inputs);
        Assert.Equal(path,plan.BasePath);
        Assert.Empty(await builder.VerifyInputsAsync(inputs,default));
        await builder.BuildAsync(Operation,inputs,null,default);
        var compare=Assert.Single(ssh.Commands,item=>item.Command.StartsWith("# v8-ci-reuse-local-base",StringComparison.Ordinal)).Command;
        var hash=Convert.ToHexStringLower(SHA256.HashData("base contents"u8));
        Assert.Contains(path,compare);
        Assert.Contains(hash,compare);
        Assert.Equal(!equal,ssh.Uploads.Any(item=>item.Path.EndsWith("/inputs/"+seed,StringComparison.Ordinal)&&item.Contents=="base contents"));
        Assert.Equal(!equal,ssh.Commands.Any(item=>item.Command.StartsWith("test -f ")&&
            item.Command.Contains("/context/inputs/"+seed+"'")&&item.Command.Contains(hash)));
        Assert.Contains("promote 'context/inputs/"+seed+"' '"+path+"' 600",ssh.Uploads.Single(item=>item.Path.EndsWith("/build.sh")).Contents);
        var saved=plan.Promote(inputs);
        Assert.Equal(path,saved.Base.ExistingServerPath);
        Assert.Null(saved.BaseUploadTarget);
        Assert.Equal(path,builder.Preview(Operation,inputs with {BaseUploadTarget=new(path,new string('0',64))}).BasePath);
        var rename=format==RemoteBaseFormat.Dump?"renamed.dt":"renamed";
        Assert.Equal("/srv/v8-ci/inputs/previous-project/base/"+rename+
            (format==RemoteBaseFormat.File?"/1Cv8.1CD":""),builder.Preview(Operation,inputs with {BaseName=rename}).BasePath);
    }

    [Fact]
    public async Task ForeignServerBaseIsRejectedBeforeUploadingTheLocalFile()
    {
        using var source=new LocalInputs();
        var ssh=new FixtureSsh { BaseReuseExit=45 };
        var builder=Builder(ssh);
        var plan=builder.Preview(Operation,source.Inputs);
        var input=source.Inputs with{BaseUploadTarget=new(plan.BasePath,plan.StorageScope)};
        var error=await Assert.ThrowsAsync<IOException>(()=>builder.BuildAsync(Operation,input,null,default));
        Assert.Contains(plan.BasePath,error.Message);
        Assert.DoesNotContain(ssh.Uploads,item=>item.Contents=="base contents");
    }

    [Theory]
    [InlineData("/srv/v8-ci/inputs/old-aaaaaaaaaaaa/bbbbbbbbbbbb/base.dt")]
    [InlineData("/srv/v8-ci/ci-image-inputs/aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa/bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb/cccccccccccccccccccccccccccccccc/base.dt")]
    public async Task LegacyBaseLocationsRemainReadableAcrossUsers(string path)
    {
        var ssh=new FixtureSsh();var builder=Builder(ssh);
        var inputs=Inputs() with{Base=new("base.dt",path){StorageScope="old-user"}};
        Assert.Equal(path,builder.Preview(Operation,inputs).BasePath);
        await builder.VerifyInputsAsync(inputs,default);
        var read=ssh.Commands.Single(item=>item.Command.Contains(path)).Command;
        Assert.DoesNotContain(".v8-ci-owner",read);
        Assert.DoesNotContain("old-user",read);
    }

    [Theory]
    [Trait("Category","Workstation")]
    [InlineData(RemoteBaseFormat.Dump)]
    [InlineData(RemoteBaseFormat.File)]
    public async Task GeneratedBasePublicationAndReadWorkAcrossUsersWithLegacyMarker(RemoteBaseFormat format)
    {
        using var source=new LocalInputs(format);
        var ssh=new FixtureSsh();var first=Builder(ssh);
        var inputs=source.Inputs with{BaseProjectName="sppr"};
        var plan=first.Preview(Operation,inputs);
        await first.BuildAsync(Operation,inputs,null,default);
        var script=ssh.Uploads.Single(item=>item.Path.EndsWith("/build.sh")).Contents;
        var promotion=script.Split('\n').Single(line=>line.StartsWith("promote 'context/inputs/",StringComparison.Ordinal)&&line.Contains("/base/"));
        var secondSsh=new FixtureSsh();
        var second=new ServerImageBuild(secondSsh,Profile with{Id=Guid.NewGuid()});
        var saved=plan.Promote(inputs);
        Assert.Equal(plan.BasePath,second.Preview(Guid.NewGuid(),saved).BasePath);
        await second.VerifyInputsAsync(saved,default);
        var read=secondSsh.Commands.Single(item=>item.Command.StartsWith("test ",StringComparison.Ordinal)&&item.Command.Contains(plan.BasePath)).Command;
        var payload=System.Text.Json.JsonSerializer.Serialize(new{Functions=script[script.IndexOf("physical_directory()",StringComparison.Ordinal)..script.IndexOf("stage=save-inputs",StringComparison.Ordinal)],
            Promotion=promotion,Read=read,Destination=plan.BasePath,Seed=format==RemoteBaseFormat.Dump?"base.dt":"1Cv8.1CD"});
        var python="""
import json,pathlib,subprocess,tempfile
p=json.loads(PAYLOAD)
with tempfile.TemporaryDirectory() as folder:
    root=pathlib.Path(folder)
    destination=pathlib.Path(p['Destination'].replace('/srv/v8-ci',str(root)))
    destination.parent.mkdir(parents=True)
    marker=root/'inputs/sppr/.v8-ci-owner'
    marker.write_text('legacy-owner')
    destination.write_text('old base')
    (root/'context/inputs').mkdir(parents=True)
    source=root/'context/inputs'/p['Seed']
    source.write_text('first user base')
    shell='set -euo pipefail\ninputs_base='+str(root/'inputs')+'\ninput_owner='+('a'*64)+'\nprepared=();backups=();promoted=()\n'+p['Functions']+'\n'+p['Promotion'].replace('/srv/v8-ci',str(root))
    for contents in ('first user base','second user base'):
        source.unlink()
        source.write_text(contents)
        subprocess.run(['bash','-c',shell],cwd=root,check=True)
        subprocess.run(['bash','-c',shell],cwd=root,check=True)
        assert destination.read_text()==contents
        subprocess.run(['bash','-c',p['Read'].replace('/srv/v8-ci',str(root))],check=True)
        assert marker.read_text()=='legacy-owner'
""".Replace("PAYLOAD",System.Text.Json.JsonSerializer.Serialize(payload),StringComparison.Ordinal);
        using var process=System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo("wsl.exe","--exec python3 -")
            {UseShellExecute=false,CreateNoWindow=true,RedirectStandardInput=true,RedirectStandardError=true})!;
        var errors=process.StandardError.ReadToEndAsync();
        await process.StandardInput.WriteAsync(python);process.StandardInput.Close();
        await process.WaitForExitAsync();
        Assert.True(process.ExitCode==0,await errors);
    }

    private sealed class Messages(List<string> messages):IProgress<string>
    { public void Report(string value)=>messages.Add(value); }

    private sealed class LocalInputs : IDisposable
    {
        private readonly DirectoryInfo directory = Directory.CreateTempSubdirectory("v8-ci-remote-image-");
        public RemoteImageInputs Inputs { get; }

        public LocalInputs(RemoteBaseFormat format = RemoteBaseFormat.Dump)
        {
            var seed = Path.Combine(directory.FullName, format == RemoteBaseFormat.Dump ? "seed.dt" : "1Cv8.1CD");
            var platform = Path.Combine(directory.FullName, "platform.run");
            File.WriteAllText(seed, "base contents");
            File.WriteAllText(platform, "platform contents");
            Inputs = new() { BaseFormat = format, Base = new(seed), Platform = new(platform) };
        }

        public void Dispose() => directory.Delete(true);
    }

    private sealed class FixtureSsh : IServerSsh
    {
        public string? PublicationReceipt {get;init;}
        public bool PublicationReadTimeout {get;init;}
        public int? StatusReadExit {get;init;}
        public int? PublicationReadExit {get;init;}
        public long StoredBytes {get;init;}=123;
        public string? ImageMetadata {get;init;}
        public bool ImageListMissing {get;init;}
        public long AvailableBytes { get; init; } = 1L << 40;
        public string? Existing { get; init; }
        public string FinalStatus { get; init; } = "running";
        public int VerificationExit { get; init; }
        public string? MissingPath { get; set; }
        public int BaseReuseExit { get; init; } = 44;
        public bool SystemReady;
        public bool BaseReady;
        public Action? InterruptUpload { get; init; }
        public bool DiscardedStaging { get; private set; }
        private bool launched;
        public List<(string Command, string? Input)> Commands { get; } = [];
        public List<(string Path, string Contents)> Uploads { get; } = [];

        public Task<ServerCommandResult> RunAsync(string command, CancellationToken ct,
            string? standardInput = null, TimeSpan? timeout = null)
        {
            Commands.Add((command, standardInput));
            if(command.StartsWith("# v8-ci-reuse-local-base",StringComparison.Ordinal))
                return Task.FromResult(new ServerCommandResult(BaseReuseExit,"",""));
            if(command.Contains("/publication'")&&PublicationReadTimeout)throw new TimeoutException("SSH timed out");
            if(command.Contains("/publication'")&&PublicationReadExit is {} exit)
                return Task.FromResult(new ServerCommandResult(exit,"",""));
            if(command.Contains("/publication'")&&PublicationReceipt is not null)
                return Task.FromResult(new ServerCommandResult(0,PublicationReceipt,""));
            if(command.StartsWith("# v8-ci-system-storage describe",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(44,"",""));
            if(command.StartsWith("# v8-ci-input-sha",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(0,new string('a',64),""));
            if (command.Contains("rm -rf -- \"$op/context\"",StringComparison.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                DiscardedStaging=true;
            }
            if(command.StartsWith("# v8-ci-storage-image-list"))return Task.FromResult(new ServerCommandResult(ImageListMissing?1:0,"{\"ID\":\"sha256:"+new string('a',64)+"\",\"Size\":\"10.7GB\"}",""));
            if(command.StartsWith("# v8-ci-storage-image"))return Task.FromResult(ImageMetadata is null?new ServerCommandResult(1,"",""):new(0,ImageMetadata,""));
            if(command.StartsWith("# v8-ci-offline-probe",StringComparison.Ordinal))
                return Task.FromResult((command.StartsWith("# v8-ci-offline-probe base")?BaseReady:SystemReady)?new ServerCommandResult(0,"sha256:"+new string('e',64)+"\n",""):new(44,"",""));
            if(command.StartsWith("# v8-ci-cache-probe",StringComparison.Ordinal))return Task.FromResult(new ServerCommandResult(44,"",""));
            if (command.Contains("v8-ci-storage-probe"))
                return Task.FromResult(new ServerCommandResult(0, $"/srv\t{AvailableBytes}\n/var/lib/docker\t{AvailableBytes}\n", ""));
            if (command.Contains("stat -c %s")) return Task.FromResult(MissingPath is not null && command.Contains(MissingPath,StringComparison.Ordinal)
                ?new ServerCommandResult(44,"","not found"):new(0,(command.Contains("seed.dt")?123:StoredBytes).ToString(System.Globalization.CultureInfo.InvariantCulture),""));
            if (command.Contains("tail -c", StringComparison.Ordinal))
            {
                if(StatusReadExit is {} statusExit)return Task.FromResult(new ServerCommandResult(statusExit,"",""));
                var state = Existing ?? (launched ? $"v8-ci-remote:{Operation:N}\n{FinalStatus}\trunner\t-\t-\t-\t-\nbuild log" : null);
                return Task.FromResult(state is null ? new ServerCommandResult(44, "", "") : new(0, state, ""));
            }
            if (command.Contains("nohup timeout", StringComparison.Ordinal)) launched = true;
            if (command.Contains("image inspect", StringComparison.Ordinal))
                return Task.FromResult(new ServerCommandResult(VerificationExit, "", ""));
            return Task.FromResult(new ServerCommandResult(MissingPath is not null&&command.Contains(MissingPath,StringComparison.Ordinal)?44:0, "", ""));
        }

        public async Task UploadAsync(Stream source, string remotePath, CancellationToken ct)
        {
            using var reader = new StreamReader(source, Encoding.UTF8, leaveOpen: true);
            Uploads.Add((remotePath, await reader.ReadToEndAsync(ct)));
            InterruptUpload?.Invoke();
        }

        public Task DownloadAsync(string remotePath, Stream target, CancellationToken ct) => throw new NotSupportedException();
    }
}
