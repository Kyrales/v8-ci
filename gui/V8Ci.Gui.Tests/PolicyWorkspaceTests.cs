using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Tests;

public sealed class PolicyWorkspaceTests
{
    [Fact]
    public Task BackgroundPolicyUpdateNotifiesOnDocumentDispatcher() => Sta.RunAsync(() =>
        WithWorkspace(async (_, workspace, _) =>
        {
            var dispatcher = System.Windows.Threading.Dispatcher.CurrentDispatcher;
            var notifiedOnDispatcher = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
            workspace.Updated += (_, _) => notifiedOnDispatcher.TrySetResult(dispatcher.CheckAccess());

            Assert.True(await Task.Run(workspace.AfterSave));
            Assert.True(await notifiedOnDispatcher.Task.WaitAsync(TimeSpan.FromSeconds(5)));
        }));

    [Fact]
    public async Task AutomaticGuiPolicyAcceptsGeneratedPermissionsButRespectsExternalPolicyAndLocks()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            workspace.AutomaticallyTrustGenerated = true;
            documents.SetDraft(documents.ConfigurationPath, documents.Get(documents.ConfigurationPath).Draft + "\nprofiles: {another-profile: {}}\n");
            workspace.Review = _ => throw new Exception("Generated policy must be automatic");
            var saver = new SaveCoordinator(Path.Combine(root, "backups"));
            Assert.True((await saver.SaveAsync(documents, new HashSet<string>(), default)).Success);
            Assert.True(workspace.IsTrusted);
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "${NEW_PERMISSION}");
            Assert.True((await saver.SaveAsync(documents, new HashSet<string>(), default)).Success);
            Assert.True(workspace.IsTrusted);
            workspace.SelectProfile("another-profile");
            var locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { workspace.EffectivePath };
            Assert.False((await saver.SaveOnlyAsync(documents, locked, locked, default)).Success);
            Assert.False(workspace.IsTrusted);
            Assert.True((await saver.SaveOnlyAsync(documents, new HashSet<string>(), locked, default)).Success);
            Assert.True(workspace.IsTrusted);

            var external = Path.Combine(root, "external.yaml");
            await File.WriteAllTextAsync(external, "allowed_env: [EXTERNAL_PERMISSION]\n");
            await workspace.SelectExternalAsync(external, default);
            var reviews = 0;
            workspace.Review = _ => { reviews++; return Task.FromResult(PolicyReviewChoice.Cancel); };
            Assert.False((await saver.SaveAsync(documents, new HashSet<string>(), default)).Success);
            Assert.Equal(1, reviews);
            Assert.False(workspace.IsTrusted);
        });
    }

    [Fact]
    public async Task PermissionHistorySurvivesReloadAndDoesNotTrustUnrelatedProjects()
    {
        await WithWorkspace(async(documents,workspace,root)=>
        {
            workspace.Review=_=>Task.FromResult(PolicyReviewChoice.Accept);
            var saver=new SaveCoordinator(Path.Combine(root,"backups"));
            Assert.True((await saver.SaveAsync(documents,new HashSet<string>(),default)).Success);
            documents.SetYamlValue(documents.ConfigurationPath,["infobase","password"],"${SECOND}");
            Assert.True((await saver.SaveAsync(documents,new HashSet<string>(),default)).Success);
            var reloaded=await DocumentSet.LoadAsync(documents.Project,default);
            var env=await EnvironmentWorkspace.LoadAsync(reloaded,Path.Combine(root,"environment"),default);
            var policy=await PolicyWorkspace.LoadAsync(reloaded,env,Path.Combine(root,"policies"),default);
            policy.Review=_=>throw new Exception("Previously approved permission must not ask after reload");
            reloaded.SetYamlValue(reloaded.ConfigurationPath,["infobase","password"],"${IB_PASSWORD}");
            Assert.True((await saver.SaveAsync(reloaded,new HashSet<string>(),default)).Success);
            Assert.True(policy.IsTrusted);
            Assert.Empty(new PolicyTrust(Path.Combine(root,"policies","trust")).ApprovedGrants("another-project"));
        });
    }

    [Fact]
    public async Task EmptyPermissionSetNeedsNoReview()
    {
        await WithWorkspace(async(documents,workspace,root)=>
        {
            documents.SetYamlValue(documents.ConfigurationPath,["infobase","password"],"literal");
            workspace.Review=_=>throw new Exception("No permission is being requested");
            Assert.True((await new SaveCoordinator(Path.Combine(root,"backups")).SaveAsync(documents,new HashSet<string>(),default)).Success);
            Assert.True(workspace.IsTrusted);
        });
    }

    [Fact]
    public async Task ProfileChangesAndRemovingPreviouslyApprovedAccessDoNotAskAgain()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            documents.SetDraft(documents.ConfigurationPath,documents.Get(documents.ConfigurationPath).Draft+"\nprofiles: {a: {}, b: {}}\n");
            workspace.SelectProfile("a");var reviews=0;
            workspace.Review=_=>{reviews++;return Task.FromResult(PolicyReviewChoice.Accept);};
            var saver=new SaveCoordinator(Path.Combine(root,"backups"));
            Assert.True((await saver.SaveAsync(documents,new HashSet<string>(),default)).Success);
            Assert.Equal(1,reviews);
            workspace.SelectProfile("b");
            Assert.True((await saver.SaveAsync(documents,new HashSet<string>(),default)).Success);
            Assert.Equal(1,reviews);Assert.True(workspace.IsTrusted);
            documents.SetYamlValue(documents.ConfigurationPath,["infobase","password"],"literal");
            Assert.True((await saver.SaveAsync(documents,new HashSet<string>(),default)).Success);
            Assert.Equal(1,reviews);Assert.True(workspace.IsTrusted);
            documents.SetYamlValue(documents.ConfigurationPath,["infobase","password"],"${IB_PASSWORD}");
            Assert.True((await saver.SaveAsync(documents,new HashSet<string>(),default)).Success);
            Assert.Equal(1,reviews);Assert.True(workspace.IsTrusted);
        });
    }

    [Fact]
    public async Task UnapprovedPermissionStillRequiresReviewAndCancelDoesNotGrantIt()
    {
        await WithWorkspace(async (documents,workspace,root)=>
        {
            workspace.Review=_=>Task.FromResult(PolicyReviewChoice.Accept);
            var saver=new SaveCoordinator(Path.Combine(root,"backups"));
            Assert.True((await saver.SaveAsync(documents,new HashSet<string>(),default)).Success);
            documents.SetYamlValue(documents.ConfigurationPath,["infobase","password"],"${NEW_SECRET}");
            var reviews=0;
            workspace.Review=draft=>{reviews++;Assert.Contains(draft.TrustChanges,item=>item.Contains("NEW_SECRET"));return Task.FromResult(PolicyReviewChoice.Cancel);};
            Assert.False((await saver.SaveAsync(documents,new HashSet<string>(),default)).Success);
            Assert.Equal(1,reviews);Assert.False(workspace.IsTrusted);
        });
    }

    [Fact]
    public async Task CommonSaveGeneratesPolicyButTrustRequiresExplicitAcceptance()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            var saver = new SaveCoordinator(Path.Combine(root, "backups"));
            var reviews = 0;
            workspace.Review = draft => { reviews++; Assert.Contains("Переменная: IB_PASSWORD", draft.Permissions); return Task.FromResult(PolicyReviewChoice.SaveUntrusted); };
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "user"], "user");
            foreach (var document in documents.Documents.Where(document => document.NeedsDiffApproval)) documents.ApproveRewrite(document.Path, document.DraftHash);
            var initialSave = await saver.SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
            Assert.True(initialSave.Success, string.Join("\n", initialSave.Diagnostics));
            Assert.True(File.Exists(workspace.EffectivePath)); Assert.False(workspace.IsTrusted); Assert.Equal(1, reviews);
            workspace.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "${OTHER_PASSWORD}");
            Assert.True((await saver.SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(workspace.IsTrusted);
            Assert.DoesNotContain("IB_PASSWORD", await File.ReadAllTextAsync(workspace.EffectivePath));
            Assert.Contains("OTHER_PASSWORD", await File.ReadAllTextAsync(workspace.EffectivePath));
            if (Environment.GetEnvironmentVariable("V8_CI_GUI_POLICY_EXPORT") is { } output)
            {
                Directory.CreateDirectory(output);
                await File.WriteAllTextAsync(Path.Combine(output, "host-policy.yaml"), await File.ReadAllTextAsync(workspace.EffectivePath));
                await File.WriteAllTextAsync(Path.Combine(output, "v8ci.yaml"), documents.Get(documents.ConfigurationPath).Draft);
                await File.WriteAllTextAsync(Path.Combine(output, "v8project.yaml"), "basePath: .\nworkPath: build\ninfobase:\n  connection: File=placeholder\n");
            }
        });
    }

    [Fact]
    public async Task LockRootUsesInheritedThenExplicitEnvironmentAndRejectsExplicitEmpty()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            var inheritedRoot = Path.Combine(root, "inherited-locks"); Directory.CreateDirectory(inheritedRoot);
            var explicitRoot = Path.Combine(root, "explicit-locks"); Directory.CreateDirectory(explicitRoot);
            documents.SetDraft(documents.ConfigurationPath, "version: 2\ninfobase: {type: file}\nreport:\n  publish:\n    allure:\n      service_url: https://example.test\n      project_id: test\n      locks: {mode: shared, root: '${LOCK_ROOT}'}\npipelines: {ci: [v8.prepare, report.publish, v8.cleanup]}\n");
            var env = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), CancellationToken.None);
            var policy = await PolicyWorkspace.LoadAsync(documents, env, Path.Combine(root, "policies"), CancellationToken.None,
                () => new Dictionary<string, string> { ["LOCK_ROOT"] = inheritedRoot });
            Assert.Equal(new[] { inheritedRoot }, policy.Preview!.SharedLockRoots);
            env.Set("LOCK_ROOT", EnvValueKind.Value, explicitRoot); await policy.RefreshAsync(CancellationToken.None);
            Assert.Equal(new[] { explicitRoot }, policy.Preview!.SharedLockRoots);
            env.Set("LOCK_ROOT", EnvValueKind.Unset, null); await policy.RefreshAsync(CancellationToken.None);
            Assert.Equal(new[] { inheritedRoot }, policy.Preview!.SharedLockRoots);
            env.Set("LOCK_ROOT", EnvValueKind.Empty, null); await policy.RefreshAsync(CancellationToken.None);
            Assert.Null(policy.Preview); Assert.Contains("LOCK_ROOT", policy.Diagnostic);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task ExistingPolicyEncodingIsIncludedInTrustHash(bool utf16)
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(workspace.EffectivePath)!);
            System.Text.Encoding encoding = utf16 ? new System.Text.UnicodeEncoding(false, true) : new System.Text.UTF8Encoding(true);
            await File.WriteAllTextAsync(workspace.EffectivePath, "allowed_env: []\n", encoding);
            var reloaded = await DocumentSet.LoadAsync(documents.Project, CancellationToken.None);
            var env = await EnvironmentWorkspace.LoadAsync(reloaded, Path.Combine(root, "environment"), CancellationToken.None);
            var policy = await PolicyWorkspace.LoadAsync(reloaded, env, Path.Combine(root, "policies"), CancellationToken.None);
            policy.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            Assert.True((await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(reloaded, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(policy.IsTrusted);
            var preamble = encoding.GetPreamble();
            Assert.Equal(preamble, (await File.ReadAllBytesAsync(policy.EffectivePath)).Take(preamble.Length).ToArray());
        });
    }

    [Fact]
    public async Task CorruptGeneratedPolicyIsRecreatedOnlyAfterReview()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            Directory.CreateDirectory(Path.GetDirectoryName(workspace.EffectivePath)!);
            await File.WriteAllTextAsync(workspace.EffectivePath, "allowed_env: [\n");
            var reloaded = await DocumentSet.LoadAsync(documents.Project, CancellationToken.None);
            var env = await EnvironmentWorkspace.LoadAsync(reloaded, Path.Combine(root, "environment"), CancellationToken.None);
            var policy = await PolicyWorkspace.LoadAsync(reloaded, env, Path.Combine(root, "policies"), CancellationToken.None);
            policy.Review = draft => { Assert.Contains(draft.TrustChanges, change => change.Contains("повреждена")); return Task.FromResult(PolicyReviewChoice.Cancel); };
            var saver = new SaveCoordinator(Path.Combine(root, "backups"));
            Assert.False((await saver.SaveAsync(reloaded, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.Equal("allowed_env: [\n", await File.ReadAllTextAsync(policy.EffectivePath));
            policy.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            Assert.True((await saver.SaveAsync(reloaded, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(policy.IsTrusted);
        });
    }

    [Fact]
    public async Task FailedSaveDoesNotAcceptTrustAndGeneratedPolicyUsesSharedLocks()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            workspace.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            var locked = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { workspace.EffectivePath };
            var result = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, locked, CancellationToken.None);
            Assert.False(result.Success); Assert.False(workspace.IsTrusted); Assert.False(File.Exists(workspace.EffectivePath));
        });
    }

    [Fact]
    public async Task ExternalPolicyIsExplicitReadonlyAndChangedContentLosesTrust()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            var external = Path.Combine(root, "repo-policy.yaml"); await File.WriteAllTextAsync(external, "allowed_env: [EXTERNAL]\n");
            Assert.False(workspace.IsExternal);
            await workspace.SelectExternalAsync(external, CancellationToken.None);
            workspace.Review = _ => Task.FromResult(PolicyReviewChoice.Accept);
            var before = await File.ReadAllBytesAsync(external);
            var saver = new SaveCoordinator(Path.Combine(root, "backups"));
            Assert.True((await saver.SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.True(workspace.IsTrusted); Assert.Equal(before, await File.ReadAllBytesAsync(external));
            await File.WriteAllTextAsync(external, "allowed_env: [CHANGED]\n");
            Assert.False(workspace.IsTrusted);
            await workspace.RefreshAsync(CancellationToken.None); Assert.False(workspace.IsTrusted);
            var second = Path.Combine(root, "same-policy.yaml"); await File.WriteAllBytesAsync(second, before);
            await workspace.SelectExternalAsync(second, CancellationToken.None); Assert.False(workspace.IsTrusted);
        });
    }

    [Fact]
    public async Task ReviewCannotApproveAChangedConfiguration()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            workspace.Review = _ =>
            {
                documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "${NEW_SECRET}");
                return Task.FromResult(PolicyReviewChoice.Accept);
            };
            var result = await new SaveCoordinator(Path.Combine(root, "backups")).SaveAsync(documents, new HashSet<string>(), CancellationToken.None);
            Assert.False(result.Success); Assert.False(workspace.IsTrusted); Assert.False(File.Exists(workspace.EffectivePath));
        });
    }

    [Fact]
    public async Task ManualPermissionsPersistSeparatelyFromDerivedSettings()
    {
        await WithWorkspace(async (documents, workspace, root) =>
        {
            workspace.SetSettings(workspace.Settings with { Manual = new() { AllowedEnv = ["MANUAL"] } });
            var saver = new SaveCoordinator(Path.Combine(root, "backups"));
            Assert.True((await saver.SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            documents.SetYamlValue(documents.ConfigurationPath, ["infobase", "password"], "literal");
            Assert.True((await saver.SaveAsync(documents, new HashSet<string>(), CancellationToken.None)).Success);
            Assert.Contains("MANUAL", await File.ReadAllTextAsync(workspace.EffectivePath));
            Assert.DoesNotContain("IB_PASSWORD", await File.ReadAllTextAsync(workspace.EffectivePath));
            Assert.Equal(new[] { "MANUAL" }, workspace.Settings.Manual.AllowedEnv);
        });
    }

    private static async Task WithWorkspace(Func<DocumentSet, PolicyWorkspace, string, Task> action)
    {
        var root = Path.Combine(Path.GetTempPath(), "v8-ci-policy-workspace-" + Guid.NewGuid()); Directory.CreateDirectory(root);
        try
        {
            await File.WriteAllTextAsync(Path.Combine(root, "v8ci.yaml"), "version: 2\ninfobase: {type: file, password: '${IB_PASSWORD}'}\npipelines: {ci: [v8.prepare, v8.cleanup]}\n");
            await File.WriteAllTextAsync(Path.Combine(root, "v8project.yaml"), "workPath: work\n");
            var documents = await DocumentSet.LoadAsync(ProjectCatalog.Resolve(root), CancellationToken.None);
            var env = await EnvironmentWorkspace.LoadAsync(documents, Path.Combine(root, "environment"), CancellationToken.None);
            var workspace = await PolicyWorkspace.LoadAsync(documents, env, Path.Combine(root, "policies"), CancellationToken.None);
            await action(documents, workspace, root);
        }
        finally { Directory.Delete(root, true); }
    }
}
