using V8Ci.Gui.Servers;
using System.IO;
using System.Text.Json;

namespace V8Ci.Gui.Tests;

public sealed class ReadableInputPathsTests
{
    [Fact]
    public void GitSuffixIsRemovedExactlyOnce()
    {
        var inputs=Inputs with{BaseProjectName=ServerImageBuild.RepositoryName("https://example.test/team/foo.git.git")};
        Assert.Equal("/srv/v8-ci/inputs/foo_git/base/base.dt",new ServerImageBuild(null!,Profile).Preview(Guid.NewGuid(),inputs).BasePath);
    }

    [Fact]
    public void RecoveredOperationUsesRecordedBasePathInsteadOfCurrentNaming()
    {
        const string path="/srv/v8-ci/inputs/previous_name/base/base.dt";
        var state=new RemoteImageBuildState(Guid.NewGuid(),"succeeded","complete","local/test:1.2.3_no-edt_dt",null,null,null,null,"",true)
            {InputHashes=new(new string('a',64),null){BasePath=path,BaseStorageScope="legacy"}};
        var restored=ServerImageBuild.OperationInputs(state,Inputs with{BaseProjectName="new_name"});
        Assert.Equal(path,new ServerImageBuild(null!,Profile).Preview(state.OperationId,restored).BasePath);
        Assert.Equal("legacy",restored.Base.StorageScope);
    }

    [Theory]
    [InlineData("https://gitflic.ru/project/rt-vt/sppr.git")]
    [InlineData("https://gitflic.ru/project/rt-vt/sppr/")]
    [InlineData("ssh://git@gitflic.ru/rt-vt/sppr.git")]
    [InlineData("git@gitflic.ru:rt-vt/sppr.git")]
    public void GitOriginDefinesOneSharedBaseDirectoryAcrossWindowsProjects(string origin)
    {
        var name=ServerImageBuild.RepositoryName(origin);
        Assert.Equal("sppr",name);
        var firstProfile=ServerProjectProfiles.ForProject(Profile,new("one",Path.Combine(Path.GetTempPath(),"one","v8ci.yaml")));
        var secondProfile=ServerProjectProfiles.ForProject(Profile,new("two",Path.Combine(Path.GetTempPath(),"two","v8ci.yaml")));
        var inputs=Inputs with {BaseProjectName=name};
        var first=new ServerImageBuild(null!,firstProfile).Preview(Guid.NewGuid(),inputs);
        var second=new ServerImageBuild(null!,secondProfile).Preview(Guid.NewGuid(),inputs);
        Assert.Equal("/srv/v8-ci/inputs/sppr/base/base.dt",first.BasePath);
        Assert.Equal(first.BasePath,second.BasePath);
        var saved=first.Promote(inputs);
        Assert.Equal(first.BasePath,new ServerImageBuild(null!,secondProfile).Preview(Guid.NewGuid(),saved).BasePath);
    }

    [Theory]
    [InlineData(null)]
    [InlineData("https://gitlab.example/team/different-name")]
    public void CapturedRepositoryNameOverridesServerAndCiLabelsForNewAndReplacementBases(string? projectUrl)
    {
        var project=new LocalProjectKey("configured-id",Path.Combine(Path.GetTempPath(),"v8_ci_gitlab","v8ci.yaml"));
        var profile=ServerProjectProfiles.ForProject(Profile,project) with
            {ProjectUrl=projectUrl,Name="Ubuntu 24",ImageRepository="other-image"};
        var builder=new ServerImageBuild(null!,profile);
        var inputs=Inputs with {BaseProjectName="v8_ci_gitlab",BaseFormat=RemoteBaseFormat.File,Base=new(@"F:\project\build\ib_extend\1Cv8.1CD")};
        var plan=builder.Preview(Guid.NewGuid(),inputs);
        const string expected="/srv/v8-ci/inputs/v8_ci_gitlab/base/ib_extend/1Cv8.1CD";
        Assert.Equal(expected,plan.BasePath);
        var oldPath="/srv/v8-ci/inputs/ubuntu_24-172b5226f6ed/base/ib_extend/1Cv8.1CD";
        var replacement=inputs with {BaseUploadTarget=new(oldPath,plan.StorageScope)};
        var replaced=builder.Preview(Guid.NewGuid(),replacement);
        Assert.Equal(expected,replaced.BasePath);
        Assert.Null(replaced.RetainedBaseUploadTarget);
        var saved=inputs with {Base=inputs.Base with {ExistingServerPath=oldPath,StorageScope=plan.StorageScope}};
        Assert.Equal(oldPath,builder.Preview(Guid.NewGuid(),saved).BasePath);
    }

    [Fact]
    public void SharedContentHasOneReadablePathPerVersionAcrossProjects()
    {
        var inputs=Inputs with{Platform=Inputs.Platform with{ContentSha256=new string('a',64)},RunnerSha256=new string('b',64)};
        var first=new ServerImageBuild(null!,Profile).Preview(Guid.NewGuid(),inputs);
        var second=new ServerImageBuild(null!,Profile with{ProjectUrl="https://other.example/team/another"}).Preview(Guid.NewGuid(),inputs);
        Assert.Equal(first.PlatformPath,second.PlatformPath);
        Assert.Equal(first.RunnerPath,second.RunnerPath);
        Assert.NotEqual(first.BasePath,second.BasePath);
        var changed=new ServerImageBuild(null!,Profile).Preview(Guid.NewGuid(),inputs with{Platform=inputs.Platform with{ContentSha256=new string('c',64)}});
        Assert.Equal(first.PlatformPath,changed.PlatformPath);
        Assert.Equal("/srv/v8-ci/inputs/software/platform/8_5_4_2072/platform.run",first.PlatformPath);
    }

    [Fact]
    public void ProjectsWithoutProviderHaveSeparateStableBaseOwnership()
    {
        var root=Path.Combine(Path.GetTempPath(),Guid.NewGuid().ToString("N"));
        var firstProfile=ServerProjectProfiles.ForProject(Profile with{ProjectUrl=null},new("one",Path.Combine(root,"one","v8ci.yaml")));
        var secondProfile=ServerProjectProfiles.ForProject(Profile with{ProjectUrl=null},new("two",Path.Combine(root,"two","v8ci.yaml")));
        var first=new ServerImageBuild(null!,firstProfile).Preview(Guid.NewGuid(),Inputs);
        var second=new ServerImageBuild(null!,secondProfile).Preview(Guid.NewGuid(),Inputs);
        Assert.NotEqual(first.BasePath,second.BasePath);
        Assert.NotEqual(first.StorageScope,second.StorageScope);
        Assert.Equal(first.PlatformPath,second.PlatformPath);
        Assert.Equal(first.BasePath,new ServerImageBuild(null!,firstProfile with{Name="renamed"}).Preview(Guid.NewGuid(),first.Promote(Inputs)).BasePath);
    }

    [Fact]
    public void CustomBaseNameChangesOnlyTheBasePathAndSurvivesSaving()
    {
        var node=System.Text.Json.JsonSerializer.SerializeToNode(Inputs)!;
        node["BaseName"]="accounting.dt";
        var inputs=node.Deserialize<RemoteImageInputs>()!;
        var builder=new ServerImageBuild(null!,Profile);
        var plan=builder.Preview(Guid.NewGuid(),inputs);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/accounting.dt",plan.BasePath);
        Assert.Equal(builder.Preview(Guid.NewGuid(),Inputs).PlatformPath,plan.PlatformPath);
        var saved=plan.Promote(inputs);
        Assert.Equal(plan.BasePath,builder.Preview(Guid.NewGuid(),saved).BasePath);
        node=System.Text.Json.JsonSerializer.SerializeToNode(saved)!;node["BaseName"]="another_base.dt";
        var changed=node.Deserialize<RemoteImageInputs>()!;
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/another_base.dt",builder.Preview(Guid.NewGuid(),changed).BasePath);
    }

    [Theory]
    [InlineData("../other")]
    [InlineData(".")]
    [InlineData("/srv/other")]
    [InlineData("no-extension")]
    [InlineData(".dt")]
    [InlineData("../base.dt")]
    public void CustomBaseNameCannotEscapeOrOverwriteOtherComponents(string directory)
    {
        var node=System.Text.Json.JsonSerializer.SerializeToNode(Inputs)!;node["BaseName"]=directory;
        Assert.Throws<ArgumentException>(()=>new ServerImageBuild(null!,Profile).Preview(Guid.NewGuid(),node.Deserialize<RemoteImageInputs>()!));
    }
    private static readonly ServerProfile Profile=new(){ProjectUrl="https://gitlab.example/otus/v8_ci_gitlab"};
    private static RemoteImageInputs Inputs=>new()
    {
        Base=new(@"F:\project\base.dt"),Platform=new(@"C:\Downloads\server.zip"),PlatformVersion="8.5.4.2072",
        Edt=new(@"C:\Downloads\edt.tar.gz"),EdtVersion="2026.2.2",RunnerRevision="develop"
    };

    [Theory]
    [InlineData(RemoteBaseFormat.Dump,"base.dt","renamed.dt")]
    [InlineData(RemoteBaseFormat.File,"1Cv8.1CD","renamed")]
    public void RenamingLegacyShortBasePublishesToReadableRepositoryDirectory(RemoteBaseFormat format,string file,string selected)
    {
        var oldPath="/srv/v8-ci/inputs/old-aaaaaaaaaaaa/bbbbbbbbbbbb/"+file;
        var inputs=Inputs with{BaseProjectName="sppr",BaseFormat=format,Base=new(file,oldPath){StorageScope="legacy"}};
        var builder=new ServerImageBuild(null!,Profile);
        Assert.Equal(oldPath,builder.Preview(Guid.NewGuid(),inputs).BasePath);
        var renamed=inputs with{BaseName=selected};
        var plan=builder.Preview(Guid.NewGuid(),renamed);
        var expected="/srv/v8-ci/inputs/sppr/base/"+selected+(format==RemoteBaseFormat.File?"/1Cv8.1CD":"");
        Assert.Equal(expected,plan.BasePath);
        Assert.Equal(expected,builder.Preview(Guid.NewGuid(),plan.Promote(renamed)).BasePath);
    }

    [Fact]
    public void VersionsAndOriginalDumpNameProduceReadableStablePaths()
    {
        var builder=new ServerImageBuild(null!,Profile);var first=builder.Preview(Guid.NewGuid(),Inputs);
        var again=builder.Preview(Guid.NewGuid(),Inputs);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/base.dt",first.BasePath);
        Assert.Equal("/srv/v8-ci/inputs/software/platform/8_5_4_2072/platform.run",first.PlatformPath);
        Assert.Equal("/srv/v8-ci/inputs/software/edt/2026_2_2/edt.tar.gz",first.EdtPath);
        Assert.Equal(first.BasePath,again.BasePath);Assert.Equal(first.PlatformPath,again.PlatformPath);Assert.Equal(first.EdtPath,again.EdtPath);
        Assert.Equal("/srv/v8-ci/inputs/software/v8-runner/v8-runner",first.RunnerPath);
    }

    [Fact]
    public void FileDatabaseUsesItsSourceFolderName()
    {
        var inputs=Inputs with {BaseFormat=RemoteBaseFormat.File,Base=new(@"F:\bases\accounting\1Cv8.1CD")};
        var plan=new ServerImageBuild(null!,Profile).Preview(Guid.NewGuid(),inputs);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/accounting/1Cv8.1CD",plan.BasePath);
    }

    [Fact]
    public void CustomFileBaseNameChangesItsContainingFolderAndKeepsTheSharedBaseRoot()
    {
        var inputs=Inputs with {BaseFormat=RemoteBaseFormat.File,Base=new(@"F:\bases\accounting\1Cv8.1CD"),BaseName="test_base"};
        var builder=new ServerImageBuild(null!,Profile);
        var plan=builder.Preview(Guid.NewGuid(),inputs);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/test_base/1Cv8.1CD",plan.BasePath);
        var saved=plan.Promote(inputs);
        Assert.Equal("/srv/v8-ci/inputs/v8_ci_gitlab/base/updated/1Cv8.1CD",builder.Preview(Guid.NewGuid(),saved with {BaseName="updated"}).BasePath);
    }

    [Fact]
    public void StoredReadableBasesAreSharedAcrossServerProfilesAndWindowsUsers()
    {
        var builder=new ServerImageBuild(null!,Profile);
        var stored=builder.Preview(Guid.NewGuid(),Inputs).Promote(Inputs);
        var renamed=new ServerImageBuild(null!,Profile with {Name="new label"});
        var plan=renamed.Preview(Guid.NewGuid(),stored);
        Assert.Equal(stored.Base.ExistingServerPath,plan.BasePath);
        Assert.Equal(stored.RunnerServerPath,plan.RunnerPath);
        Assert.NotNull(stored.Base.StorageScope);Assert.Equal(ServerImageBuild.SoftwareStorageScope,stored.RunnerStorageScope);
        Assert.Equal(plan.BasePath,new ServerImageBuild(null!,Profile with {Id=Guid.NewGuid()}).Preview(Guid.NewGuid(),stored).BasePath);
        Assert.Equal(plan.BasePath,builder.Preview(Guid.NewGuid(),stored with {Base=stored.Base with {StorageScope=null}}).BasePath);
    }

    [Fact]
    public void RunnerVersionsAndBranchesShareOneServerFile()
    {
        var builder=new ServerImageBuild(null!,Profile);
        Assert.EndsWith("/v8-runner/v8-runner",builder.Preview(Guid.NewGuid(),Inputs with {RunnerRevision="0.11.2"}).RunnerPath);
        Assert.EndsWith("/v8-runner/v8-runner",builder.Preview(Guid.NewGuid(),Inputs with {RunnerRevision="feature/new.runner"}).RunnerPath);
    }
}
