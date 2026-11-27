using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ReadableInputPathsTests
{
    private static readonly ServerProfile Profile=new(){ProjectUrl="https://gitlab.example/otus/v8_ci_gitlab"};
    private static RemoteImageInputs Inputs=>new()
    {
        Base=new(@"F:\project\base.dt"),Platform=new(@"C:\Downloads\server.zip"),PlatformVersion="8.5.4.2072",
        Edt=new(@"C:\Downloads\edt.tar.gz"),EdtVersion="2026.2.2",RunnerRevision="develop"
    };

    [Fact]
    public void VersionsAndOriginalDumpNameProduceReadableStablePaths()
    {
        var builder=new ServerImageBuild(null!,Profile);var first=builder.Preview(Guid.NewGuid(),Inputs);
        var again=builder.Preview(Guid.NewGuid(),Inputs);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/base.dt",first.BasePath);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/platform/8_5_4_2072/platform.run",first.PlatformPath);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/edt/2026_2_2/edt.tar.gz",first.EdtPath);
        Assert.Equal(first.BasePath,again.BasePath);Assert.Equal(first.PlatformPath,again.PlatformPath);Assert.Equal(first.EdtPath,again.EdtPath);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/v8-runner/develop/v8-runner",first.RunnerPath);
    }

    [Fact]
    public void FileDatabaseUsesItsSourceFolderName()
    {
        var inputs=Inputs with {BaseFormat=RemoteBaseFormat.File,Base=new(@"F:\bases\accounting\1Cv8.1CD")};
        var plan=new ServerImageBuild(null!,Profile).Preview(Guid.NewGuid(),inputs);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/accounting/1Cv8.1CD",plan.BasePath);
    }

    [Fact]
    public void StoredReadablePathsSurviveRenamingButRejectOtherProfileOwnership()
    {
        var builder=new ServerImageBuild(null!,Profile);
        var stored=builder.Preview(Guid.NewGuid(),Inputs).Promote(Inputs);
        var renamed=new ServerImageBuild(null!,Profile with {Name="new label"});
        var plan=renamed.Preview(Guid.NewGuid(),stored);
        Assert.Equal(stored.Base.ExistingServerPath,plan.BasePath);
        Assert.Equal(stored.RunnerServerPath,plan.RunnerPath);
        Assert.NotNull(stored.Base.StorageScope);Assert.Equal(stored.Base.StorageScope,stored.RunnerStorageScope);
        Assert.Throws<ArgumentException>(()=>new ServerImageBuild(null!,Profile with {Id=Guid.NewGuid()}).Preview(Guid.NewGuid(),stored));
        Assert.Throws<ArgumentException>(()=>builder.Preview(Guid.NewGuid(),stored with {Base=stored.Base with {StorageScope=null}}));
    }

    [Fact]
    public void RunnerVersionsAndBranchNamesHaveReadableFolders()
    {
        var builder=new ServerImageBuild(null!,Profile);
        Assert.EndsWith("/v8-runner/0_11_2/v8-runner",builder.Preview(Guid.NewGuid(),Inputs with {RunnerRevision="0.11.2"}).RunnerPath);
        Assert.EndsWith("/v8-runner/feature_new_runner/v8-runner",builder.Preview(Guid.NewGuid(),Inputs with {RunnerRevision="feature/new.runner"}).RunnerPath);
    }
}
