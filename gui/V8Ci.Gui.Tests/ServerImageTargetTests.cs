using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Tests;

public sealed class ServerImageTargetTests
{
    private static readonly Guid Operation = Guid.NewGuid();
    private static readonly RemoteImageInputs Inputs = new()
    {
        Base = new("seed.dt"), Platform = new("platform.run"),
        Edt = new("edt.tar.gz"), EdtVersion = "2026.2.2"
    };

    [Fact]
    public void ExplicitLocalTargetDoesNotPushEvenForGitLabWithWorkingRemoteImage()
    {
        var profile = new ServerProfile
        {
            CiProvider = "GitLab", ProjectUrl = "https://gitlab.example/team/project",
            Registry = "local", WorkingImage = "registry.example/team/project:active"
        };
        var plan = new ServerImageBuild(null!, profile).Preview(Operation, Inputs);
        Assert.Equal("local/team/project:8.5.1.1522_2026.2.2_dt", plan.Reference);
        Assert.False(plan.RequiresPush);
        Assert.False(plan.IsActivationEligible);
        Assert.Equal("local/team/project:" + Operation.ToString("N"), plan.CandidateReference);
        Assert.Equal("registry.example/team/project:active", profile.WorkingImage);
    }

    [Fact]
    public void RemoteRegistrySelectionPreservesRepositoryAndDoesNotRequireGitLab()
    {
        var profile = new ServerProfile { Registry = "https://new.example:5443/", WorkingImage = "old.example/team/ci@sha256:" + new string('a', 64) };
        var plan = new ServerImageBuild(null!, profile).Preview(Operation, Inputs);
        Assert.Equal("new.example:5443/team/ci:8.5.1.1522_2026.2.2_dt", plan.Reference);
        Assert.True(plan.RequiresPush);
    }

    [Theory]
    [InlineData("registry.example:5443/team/ci:active", "registry.example:5443", "team/ci")]
    [InlineData("registry.example/team/ci@sha256:aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa", "registry.example", "team/ci")]
    [InlineData("local/team/ci:active", "local", "team/ci")]
    [InlineData("team/ci:active", "local", "team/ci")]
    public void LegacyWorkingImageSeedsDestination(string image, string registry, string repository)
    {
        var profile = new ServerProfile { WorkingImage = image };
        Assert.Equal(registry, ServerImageTarget.Registry(profile));
        Assert.Equal(repository, ServerImageTarget.Repository(profile));
        Assert.Equal(registry + "/" + repository, ServerImageTarget.QualifiedRepository(profile));
    }

    [Fact]
    public void DefaultsUseLastBuildThenProjectThenSelectedLocalFolder()
    {
        Assert.Equal("remote.example/team/ci", ServerImageTarget.QualifiedRepository(new() { LastBuiltImage = "remote.example/team/ci:previous" }));
        Assert.Equal("local/my-project", ServerImageTarget.QualifiedRepository(new() { ProjectUrl = "https://gitlab.example/team/My-Project.git" }));
        Assert.Equal("my-project", ServerImageTarget.Repository(new(), "My Project"));
        Assert.Equal("local/v8-ci", ServerImageTarget.QualifiedRepository(new()));
        Assert.Equal("custom/repo", ServerImageTarget.Repository(new() { ImageRepository = "custom/repo", WorkingImage = "old.example/old:active" }));
    }

    [Fact]
    public void CapturedDestinationSurvivesProfileRegistryChangesAndPromote()
    {
        var profile = new ServerProfile { Registry = "original.example", ImageRepository = "team/ci" };
        var inputs = Inputs with { TargetRepository = ServerImageTarget.QualifiedRepository(profile) };
        var first = new ServerImageBuild(null!, profile).Preview(Operation, inputs);
        var promoted = first.Promote(inputs);
        var changed = new ServerImageBuild(null!, profile with { Registry = "local" }).Preview(Operation, promoted);
        Assert.Equal(first.Reference, changed.Reference);
        Assert.True(changed.RequiresPush);
        Assert.Equal(first.CandidateReference, changed.CandidateReference);
    }

    [Theory]
    [InlineData("local", "local")]
    [InlineData("LOCAL", "local")]
    [InlineData("https://Registry.Example:5443/", "registry.example:5443")]
    [InlineData("registry:443", "registry:443")]
    public void RegistryAcceptsLocalOrHttpsAuthority(string input, string expected) =>
        Assert.Equal(expected, ServerImageTarget.NormalizeRegistry(input));

    [Fact]
    public void LegacyGitLabOperationKeepsCandidateHostWhenProfileRegistryDiffers()
    {
        var profile = new ServerProfile { CiProvider = "GitLab", ProjectUrl = "https://gitlab.example/team/project",
            Registry = "new.example", WorkingImage = "old.example:5443/team/project:working" };
        var candidate = new RemoteImageBuildState(Operation,"succeeded","complete",
            "old.example:5443/team/project:"+Operation.ToString("N"),null,null,null,null,"",false);
        var pinned = ServerImageBuild.OperationInputs(candidate,Inputs);
        var plan = new ServerImageBuild(null!,profile).Preview(Operation,pinned);
        Assert.Equal("old.example:5443/team/project",pinned.TargetRepository);
        Assert.Equal(candidate.Reference,plan.CandidateReference);
        Assert.Equal("old.example:5443/team/project:8.5.1.1522_2026.2.2_dt",plan.Reference);
        Assert.True(plan.RequiresPush);
        Assert.Equal(pinned,ServerImageBuild.OperationInputs(candidate with {Reference="other.example/ci:tag"},pinned));
    }

    [Fact]
    public void LegacyRecoveryRejectsOtherBareRepositories()
    {
        var candidate = new RemoteImageBuildState(Operation,"succeeded","complete","other:"+Operation.ToString("N"),null,null,null,null,"",false);
        Assert.Throws<ArgumentException>(()=>ServerImageBuild.OperationInputs(candidate,Inputs));
    }

    [Theory]
    [InlineData("http://registry.example")]
    [InlineData("https://name:password@registry.example")]
    [InlineData("registry.example/path")]
    [InlineData("registry.example?query")]
    [InlineData("registry")]
    public void RegistryRejectsNonAuthorityValues(string input) =>
        Assert.Throws<ArgumentException>(() => ServerImageTarget.NormalizeRegistry(input));

    [Theory]
    [InlineData("remote.example/ci:tag")]
    [InlineData("local/../ci")]
    [InlineData("unqualified")]
    [InlineData("https://remote.example/ci")]
    public void PinnedDestinationMustBeQualifiedRepositoryWithoutTag(string target) =>
        Assert.ThrowsAny<ArgumentException>(() => new ServerImageBuild(null!, new()).Preview(Operation, Inputs with { TargetRepository = target }));
}
