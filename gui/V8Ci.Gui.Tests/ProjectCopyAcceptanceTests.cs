using System.IO;
using System.Text;
using System.Text.Json;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Security;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Storage;

namespace V8Ci.Gui.Tests;

public sealed class ProjectCopyAcceptanceFactAttribute:FactAttribute
{
    public ProjectCopyAcceptanceFactAttribute(){if(string.IsNullOrEmpty(Environment.GetEnvironmentVariable("V8CI_COPY_SOURCE")))Skip="Opt-in read-only source / disposable destination verification";}
}
public sealed class ProjectCopyAcceptanceTests
{
    [ProjectCopyAcceptanceFact]
    public async Task CurrentSourceCopiesIntoDisposableTargetWithoutChangingSource()
    {
        var source=ProjectCatalog.Resolve(Environment.GetEnvironmentVariable("V8CI_COPY_SOURCE")!);
        var root=Directory.CreateTempSubdirectory("project-copy-acceptance-").FullName;
        var state=Path.Combine(root,"state");var target=Path.Combine(root,"target");Directory.CreateDirectory(target);
        var sourceConfig=new ProjectConfigurationPaths(null).Get(source);
        var sourceKey=new LocalProjectKey(source.Id,sourceConfig);
        var sourceMain=File.ReadAllBytes(sourceConfig);
        try
        {
            void CopySetting(string relative)
            {
                var original=UserStorage.PathFor(relative);if(!File.Exists(original))return;
                var next=Path.Combine(state,relative.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(next)!);File.Copy(original,next);
            }
            CopySetting("servers.json");CopySetting("local-images.json");CopySetting("preferences/configuration-paths/"+ProjectCopy.Hash(source.Id)+".json");
            foreach(var folder in new[]{"environments","build-environments"})
            {
                var relative="preferences/"+folder+"/"+ProjectCopy.Hash(source.Id)+"/environment.bin";
                var original=UserStorage.PathFor(relative);if(!File.Exists(original))continue;
                var next=Path.Combine(state,relative.Replace('/',Path.DirectorySeparatorChar));Directory.CreateDirectory(Path.GetDirectoryName(next)!);
                var document=new ConfigurationDocument(original,DocumentRole.ProtectedEnvironment,File.ReadAllBytes(original));
                File.WriteAllBytes(next,new ConfigurationDocument(next,DocumentRole.ProtectedEnvironment,null).EncodeText(document.Draft));
            }
            var secretScopes=new[]{source.Id,string.Join('\0',"local-image-base",sourceKey.Canonical().ProjectId,sourceKey.Canonical().ConfigurationPath)};
            foreach(var scope in secretScopes)
            {
                var folder=UserStorage.PathFor("security/secrets/"+ProjectCopy.Hash(scope));if(!Directory.Exists(folder))continue;
                foreach(var file in Directory.GetFiles(folder))CopySetting("security/secrets/"+ProjectCopy.Hash(scope)+"/"+Path.GetFileName(file));
            }
            var request=new ProjectCopyRequest(source.RepositoryPath,ProjectCatalog.Resolve(target),Path.Combine(target,"v8ci.yaml"),[]);
            var plan=await new ProjectCopy(state).PrepareAsync(request,default);
            var before=plan.SourceHashes.ToDictionary(pair=>pair.Key,pair=>pair.Value);
            var result=await new ProjectCopyTransaction(state).CommitAsync(plan,default);Assert.True(result.Success);
            var documents=await DocumentSet.LoadAsync(request.Target,default);
            Assert.False(documents.IsDirty);
            Assert.Empty(documents.ReferenceDiagnostics);
            var environment=await EnvironmentWorkspace.LoadAsync(documents,Path.Combine(state,"preferences","environments"),default);
            var protectedSource=Path.Combine(state,"preferences","environments",ProjectCopy.Hash(source.Id),"environment.bin");
            if(File.Exists(protectedSource))
            {
                var old=new ConfigurationDocument(protectedSource,DocumentRole.ProtectedEnvironment,File.ReadAllBytes(protectedSource));
                Assert.NotEmpty(old.Draft);
            }
            Assert.False(documents.IsDirty);
            Assert.True(File.Exists(result.ReportPath));
            var policyPath=Path.Combine(state,"security","policies",ProjectCopy.Hash(request.Target.Id),"host-policy.yaml");
            Assert.True(File.Exists(policyPath));
            Assert.True(new PolicyTrust(Path.Combine(state,"security","policies","trust")).IsTrusted(request.Target.Id,ProjectCopy.Hash(File.ReadAllBytes(policyPath)),policyPath));
            Assert.DoesNotContain("policy-trust",File.ReadAllText(result.ReportPath!));
            foreach(var (path,hash) in before)
                if(!plan.Files.Any(file=>file.TargetPath.Equals(path,StringComparison.OrdinalIgnoreCase)))
                    Assert.Equal(hash,File.Exists(path)?StorageMigration.FileHash(path):null);
            Assert.Equal(sourceMain,File.ReadAllBytes(sourceConfig));
            // Reopen proves files were committed, not merely applied to a viewmodel draft.
            var reopened=await DocumentSet.LoadAsync(request.Target,default);Assert.False(reopened.IsDirty);Assert.False(reopened.ImportGuard?.IsBlocked??false);
        }
        finally{Directory.Delete(root,true);}
    }
}
