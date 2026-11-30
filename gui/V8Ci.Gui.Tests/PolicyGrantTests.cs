using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class PolicyGrantTests
{
    [Theory]
    [InlineData("mount_roots: [data]")]
    [InlineData("approved_shared_lock_roots: [data]")]
    [InlineData("resource_registry_root: data")]
    [InlineData("continuation: {managed_state_roots: {main: data}}")]
    [InlineData("continuation: {ci_export_roots: [data]}")]
    [InlineData("continuation: {durable_lock_root: data}")]
    [InlineData("continuation: {trusted_tool_roots: [data]}")]
    public void ExistingDirectoryGrantsAreSupported(string text)
    {
        var root=Directory.CreateTempSubdirectory("policy-existing-root-").FullName;
        try
        {
            Directory.CreateDirectory(Path.Combine(root,"data"));
            Assert.Single(PolicyGrant.Read(text,Path.Combine(root,"policy.yaml")));
        }
        finally{Directory.Delete(root,true);}
    }

    [Theory]
    [InlineData("mount_roots: [data]")]
    [InlineData("approved_shared_lock_roots: [data]")]
    [InlineData("resource_registry_root: data")]
    [InlineData("continuation: {managed_state_roots: {main: data}}")]
    [InlineData("continuation: {ci_export_roots: [data]}")]
    [InlineData("continuation: {durable_lock_root: data}")]
    [InlineData("continuation: {trusted_tool_roots: [data]}")]
    public void RelativePathsAreScopedToThePolicyDirectory(string text)
    {
        var root=Directory.CreateTempSubdirectory("policy-relative-grants-").FullName;
        try
        {
            var approved=PolicyGrant.Read(text,Path.Combine(root,"first","policy.yaml"));
            var desired=PolicyGrant.Read(text,Path.Combine(root,"second","policy.yaml"));
            Assert.All(desired,grant=>Assert.False(grant.IsCoveredBy(approved)));
        }
        finally{Directory.Delete(root,true);}
    }

    [Fact]
    public void FieldOrderAndProfileCommentsDoNotCreateNewGrants()
    {
        var approved=PolicyGrant.Read("# run profile: a\nallowed_env: [SECOND, FIRST]\nmount_roots: ['C:\\work']\n");
        var desired=PolicyGrant.Read("# run profile: b\nmount_roots: ['C:\\work']\nallowed_env: [FIRST]\n");
        Assert.All(desired,grant=>Assert.True(grant.IsCoveredBy(approved)));
    }
    [Fact]
    public void SonarAndStateRootPairsCannotBeRecombinedWithoutApproval()
    {
        var approved=PolicyGrant.Read("sonar_mounts: [{endpoint: first, root: one}, {endpoint: second, root: two}]\ncontinuation: {managed_state_roots: {first: one, second: two}}\n");
        var desired=PolicyGrant.Read("sonar_mounts: [{root: two, endpoint: first}]\ncontinuation: {managed_state_roots: {first: two}}\n");
        Assert.All(desired,grant=>Assert.False(grant.IsCoveredBy(approved)));
    }
    [Fact]
    public void ContinuationLimitsCanBeReducedButNotExpanded()
    {
        var approved=PolicyGrant.Read("continuation: {max_handoff_bytes: 100, max_handoff_files: 10, max_handoff_file_bytes: 50}\n");
        Assert.All(PolicyGrant.Read("continuation: {max_handoff_bytes: 80, max_handoff_files: 5, max_handoff_file_bytes: 25}"),grant=>Assert.True(grant.IsCoveredBy(approved)));
        Assert.All(PolicyGrant.Read("continuation: {max_handoff_bytes: 101, max_handoff_files: 11, max_handoff_file_bytes: 51}"),grant=>Assert.False(grant.IsCoveredBy(approved)));
        Assert.False(Assert.Single(PolicyGrant.Read("resource_registry_root: /new/root")).IsCoveredBy(approved));
    }
    [Fact]
    public void LegacyApprovalMigratesOnlyUnchangedTrustedBytes()
    {
        var root=Directory.CreateTempSubdirectory("policy-grant-migration-").FullName;
        try
        {
            var path=Path.Combine(root,"policy.yaml");File.WriteAllText(path,"allowed_env: [PREVIOUS]\n");
            var trust=new PolicyTrust(Path.Combine(root,"trust"));var hash=ConfigurationDocument.Hash(File.ReadAllBytes(path))!;
            trust.Accept("project",hash,path);
            Assert.Equal(PolicyGrant.Read(File.ReadAllText(path)),trust.ApprovedGrants("project"));
            File.WriteAllText(path,"allowed_env: [UNAPPROVED]\n");Assert.Empty(trust.ApprovedGrants("project"));
        }
        finally{Directory.Delete(root,true);}
    }
}
