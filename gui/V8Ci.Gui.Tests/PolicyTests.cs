using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class PolicyTests
{
    [Theory]
    [InlineData("executor", "type: local", new[] { "IB_PASSWORD" }, 0, 1)]
    [InlineData("infobase", "type: file", new[] { "CI_IMAGE", "PASSTHROUGH" }, 1, 0)]
    public async Task ExplicitProfileReplacesOnlyItsOwnSection(string section, string value, string[] variables, int mounts, int locks)
    {
        await WithProject((project, documents, root) =>
        {
            documents.SetDraft(documents.ConfigurationPath, documents.Get(documents.ConfigurationPath).Draft +
                $"\nprofiles:\n  selected:\n    {section}: {{{value}}}\n");
            var builder = new PolicyBuilder(Path.Combine(root, "policies"));
            var policy = builder.Build(project, documents, false, profileName: "selected");
            Assert.Equal(variables, policy.AllowedEnv);
            Assert.Equal(mounts, policy.MountRoots.Count);
            Assert.Equal(locks, policy.SharedLockRoots.Count);
            Assert.Throws<InvalidOperationException>(() => builder.Build(project, documents, false, profileName: "missing"));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task DefaultProfileIgnoresUnusedLinuxPathsAndReplacesBaseSections()
    {
        await WithProject((project, documents, root) =>
        {
            documents.SetDraft(documents.ConfigurationPath, documents.Get(documents.ConfigurationPath).Draft + """

                default_profile: local
                profiles:
                  local:
                    executor: {type: local}
                    infobase: {type: file}
                  gitlab-server:
                    infobase:
                      type: server
                      locks: {mode: shared, root: /srv/sppr-ci/locks/infobase}
                """);
            var policy = new PolicyBuilder(Path.Combine(root, "policies")).Build(project, documents, false);
            Assert.Empty(policy.MountRoots);
            Assert.Empty(policy.SharedLockRoots);
            Assert.Empty(policy.AllowedEnv);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task SonarRootFollowsConfiguredRunnerProjectDirectory()
    {
        await WithProject((project, documents, root) =>
        {
            var sources = Directory.CreateDirectory(Path.Combine(root, "sources")).FullName;
            documents.SetDraft(documents.ConfigurationPath,
                documents.Get(documents.ConfigurationPath).Draft.Replace("pipelines: {}", "pipelines: {ci: [sonar.scan]}") +
                "\nproject: sources/v8project.yaml\nsonar:\n  server_url: http://sonar:9000\n");
            var policy = new PolicyBuilder(Path.Combine(root, "policies")).Build(project, documents, false);
            Assert.Contains(sources, policy.MountRoots);
            Assert.DoesNotContain(project.RepositoryPath, policy.MountRoots);
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task SonarRequestsProjectRootOnlyWhenUsed(bool used)
    {
        await WithProject((project, documents, root) =>
        {
            documents.SetDraft(documents.ConfigurationPath,
                documents.Get(documents.ConfigurationPath).Draft.Replace("pipelines: {}",
                    used ? "pipelines: {ci: [sonar.scan]}" : "pipelines: {}") +
                "\nsonar:\n  server_url: http://sonar:9000\n");
            var policy = new PolicyBuilder(Path.Combine(root, "policies")).Build(project, documents, false);
            Assert.Equal(used, policy.MountRoots.Contains(project.RepositoryPath));
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task OrdinaryPolicyDoesNotRequireResourceRegistry()
    {
        await WithProject((project, documents, root) =>
        {
            var draft = new PolicyBuilder(Path.Combine(root, "policies")).Build(project, documents, false);
            Assert.DoesNotContain("resource_registry_root", draft.Text);
            Assert.DoesNotContain(draft.Permissions, value => value.StartsWith("Реестр рабочих баз:"));
            return Task.CompletedTask;
        });
    }
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task GitLabReleasePermissionsFollowUsedSteps(bool publish)
    {
        await WithProject(async (project, documents, root) =>
        {
            var yaml = documents.Get(documents.ConfigurationPath).Draft.Replace("pipelines: {}", publish ? "pipelines: {ci: [release.publish]}" : "pipelines: {}");
            documents.SetDraft(documents.ConfigurationPath, yaml + "\nrelease:\n  publish:\n    gitlab:\n      api_url: ${GITLAB_API_URL}\n      project: ${GITLAB_PROJECT}\n      token: ${GITLAB_API_TOKEN}\n");
            var policy = new PolicyBuilder(Path.Combine(root, "policies")).Build(project, documents, false);
            Assert.Equal(publish, policy.AllowedEnv.Contains("GITLAB_API_TOKEN"));
            Assert.Equal(publish, policy.AllowedEnv.Contains("GITLAB_PROJECT"));
            Assert.Equal(publish, policy.AllowedEnv.Contains("GITLAB_API_URL"));
        });
    }

    [Fact]
    public async Task AutoPolicyIncludesOnlyUsedReferences()
    {
        await WithProject(async (project, documents, root) =>
        {
            var policy = new PolicyBuilder(Path.Combine(root, "policies")).Build(project, documents, false);
            Assert.Equal(new[] { "CI_IMAGE", "IB_PASSWORD", "PASSTHROUGH" }, policy.AllowedEnv);
            Assert.DoesNotContain("UNUSED_SECRET", policy.Text);
            Assert.DoesNotContain("COMMENT_SECRET", policy.Text);
            Assert.DoesNotContain("UNKNOWN_SECRET", policy.Text);
            Assert.Single(policy.MountRoots);
            Assert.Equal(Path.Combine(project.RepositoryPath, "mount"), policy.MountRoots[0]);
            Assert.DoesNotContain("F:/", policy.MountRoots);
            Assert.Single(policy.SharedLockRoots);
            Assert.DoesNotContain("actual-password", policy.Text);
        });
    }

    [Fact]
    public async Task UnusedAutoPermissionRemoved()
    {
        await WithProject(async (project, documents, root) =>
        {
            var builder = new PolicyBuilder(Path.Combine(root, "policies"));
            var before = builder.Build(project, documents, false);
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "actual-password");
            var after = builder.Build(project, documents, false);
            Assert.Contains("IB_PASSWORD", before.AllowedEnv);
            Assert.DoesNotContain("IB_PASSWORD", after.AllowedEnv);
            Assert.NotEqual(before.ContentHash, after.ContentHash);
        });
    }

    [Fact]
    public async Task RepositoryPolicyDoesNotGainTrust()
    {
        await WithProject(async (project, documents, root) =>
        {
            var draft = new PolicyBuilder(Path.Combine(root, "policies")).Build(project, documents, false);
            var trust = new PolicyTrust(Path.Combine(root, "trust"));
            Assert.False(trust.IsTrusted(project.Id, draft.ContentHash));
            trust.Accept(project.Id, draft.ContentHash);
            Assert.True(new PolicyTrust(Path.Combine(root, "trust")).IsTrusted(project.Id, draft.ContentHash));
            Assert.False(trust.IsTrusted(project.Id, new string('A', 64)));
            Assert.False(trust.IsTrusted("other-project", draft.ContentHash));
        });
    }

    [Fact]
    public async Task StagedOffByDefault()
    {
        await WithProject(async (project, documents, root) =>
        {
            var builder = new PolicyBuilder(Path.Combine(root, "policies"));
            var draft = builder.Build(project, documents, false);
            Assert.False(draft.StagedEnabled);
            Assert.DoesNotContain("continuation:", draft.Text);
            Assert.Throws<InvalidOperationException>(() => builder.Build(project, documents, true));
        });
    }

    [Fact]
    public async Task LockDefaultIsSharedAndUnusedProviderDoesNotGrantPermission()
    {
        await WithProject(async (project, documents, root) =>
        {
            new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator").Remove(["infobase", "locks", "mode"]);
            documents.SetDraft(documents.ConfigurationPath, documents.Get(documents.ConfigurationPath).Draft + "\nnotify:\n  send:\n    telegram:\n      token: ${UNUSED_TOKEN}\n");
            var policy = new PolicyBuilder(Path.Combine(root, "policies")).Build(project, documents, false);
            Assert.Single(policy.SharedLockRoots);
            Assert.DoesNotContain("UNUSED_TOKEN", policy.AllowedEnv);
        });
    }

    [Fact]
    public async Task ContinuationRequiresExplicitPathsAndIncludesTheirPermissions()
    {
        await WithProject(async (project, documents, root) =>
        {
            var state = Path.Combine(root, "state"); Directory.CreateDirectory(state);
            var exports = Path.Combine(root, "export"); Directory.CreateDirectory(exports);
            var tools = Path.Combine(root, "tools"); Directory.CreateDirectory(tools);
            var tool = Path.Combine(tools, "v8-ci.exe"); await File.WriteAllBytesAsync(tool, [1, 2, 3]);
            var options = new ContinuationPolicySettings { ManagedStateRoots = new() { ["main"] = state }, CiExportRoots = [exports],
                DurableLockRoot = Path.Combine(root, "locks"), RunnerInstanceId = "test-runner", ToolPaths = [tool] };
            var builder = new PolicyBuilder(Path.Combine(root, "policies"));
            var policy = builder.Build(project, documents, true, continuation: options);
            Assert.True(policy.StagedEnabled); Assert.Contains("continuation:", policy.Text);
            Assert.Contains(policy.Permissions, value => value.Contains("Состояние CI main"));
            Assert.Contains(policy.Permissions, value => value.Contains("Инструменты CI"));
            Assert.Throws<InvalidOperationException>(() => builder.Build(project, documents, true, continuation: options with { ProcessLease = "0s" }));
            Assert.Throws<InvalidOperationException>(() => builder.Build(project, documents, true, continuation: options with { ToolPaths = [root] }));
            Assert.Throws<InvalidOperationException>(() => builder.Build(project, documents, true, continuation: options with { MaxHandoffFiles = 2049 }));
        });
    }

    [Fact]
    public async Task BroadOrUnresolvedRootsRequireCorrection()
    {
        await WithProject(async (project, documents, root) =>
        {
            var builder = new PolicyBuilder(Path.Combine(root, "policies"));
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "mounts", "0", "source"], Path.GetPathRoot(root)!);
            Assert.Throws<InvalidOperationException>(() => builder.Build(project, documents, false));
            documents.SetYamlValue(documents.ConfigurationPath, ["executor", "mounts", "0", "source"], "${MOUNT}");
            Assert.Throws<InvalidOperationException>(() => builder.Build(project, documents, false));
            Assert.Throws<InvalidOperationException>(() => builder.Build(project, documents, false, new Dictionary<string, string> { ["MOUNT"] = Path.Combine(root, "mount") }));
        });
    }

    private static async Task WithProject(Func<ProjectIdentity, DocumentSet, string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-policy-" + Guid.NewGuid());
        Directory.CreateDirectory(Path.Combine(root, "mount")); Directory.CreateDirectory(Path.Combine(root, "locks"));
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), """
                version: 2
                # ${COMMENT_SECRET}
                unknown: ${UNKNOWN_SECRET}
                executor:
                  type: docker
                  image: ${CI_IMAGE}
                  env: [PASSTHROUGH]
                  mounts:
                    - source: mount
                      target: /mnt
                infobase:
                  type: server
                  password: ${IB_PASSWORD}
                  locks:
                    mode: shared
                    root: locks
                pipelines: {}
                """);
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            await File.WriteAllTextAsync(Path.Combine(root, ".env"), "UNUSED_SECRET=actual-password\n");
            var project = ProjectCatalog.Resolve(root);
            await action(project, await DocumentSet.LoadAsync(project, CancellationToken.None), root);
        }
        finally { Directory.Delete(root, true); }
    }
}
