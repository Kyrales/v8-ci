using System.IO;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Projects;

public sealed partial class ProjectImport
{
    private async Task ImportBuildParametersAsync(DocumentSet source,DocumentSet target,Func<string,string?> mapPath,
        IReadOnlySet<string> keepPaths,Dictionary<string,string?> hashes,ISet<string> required,List<string> excluded,CancellationToken ct)
    {
        var root=buildEnvironmentRoot ?? (stateRoot is null ? null : Path.Combine(stateRoot,"build-environments"));
        var original=await BuildEnvironmentWorkspace.LoadAsync(source,root,ct);
        var document=source.Get(original.ProtectedPath);hashes[document.Path]=document.OriginalHash;
        var destination=await BuildEnvironmentWorkspace.LoadAsync(target,root,ct);
        destination.UseProtected();
        foreach(var entry in destination.Current.Entries)destination.Remove(entry.Name);
        if(document.OriginalHash is null)return;
        excluded.Add(document.Path);
        if(original.Source!=EnvironmentSource.Protected)throw new IOException("Параметры сборки источника должны храниться в защищённом хранилище.");
        var secretValues=original.Current.Entries.Where(entry=>entry.Kind==EnvValueKind.SecretReference || ScriptAdapter.IsLegacyCredential(entry.Name))
            .Select(entry=>original.ReadValue(entry.Name)).Where(value=>!string.IsNullOrEmpty(value)).Cast<string>().ToArray();
        foreach(var entry in original.Current.Entries)
        {
            var value=original.ReadValue(entry.Name);
            if(entry.Kind is EnvValueKind.SecretReference or EnvValueKind.Unset || ScriptAdapter.IsLegacyCredential(entry.Name) || entry.Name=="CI_IMAGE_NAME" ||
                value is null || !ScriptAdapter.ValidLegacyParameter(entry.Name,value) || secretValues.Any(secret=>value.Contains(secret,StringComparison.Ordinal)))
            {
                destination.Set(entry.Name,EnvValueKind.Unset,null);required.Add(entry.Name);continue;
            }
            if(entry.Name=="CI_PROJECT_NAME")value=Path.GetFileName(target.Project.RepositoryPath);
            if(entry.Name is "PUSH_IMAGE" or "DOCKER_SYSTEM_PRUNE" or "REBUILD_ONEC_PLATFORM" or "REBUILD_EDT")value="false";
            if(entry.Name is "BASE_IB_PATH" or "ONEC_DESIGNER_PATH" && value.Length!=0)
            {
                var path=CanonicalRequested(Path.GetFullPath(value,source.Project.RepositoryPath));
                var mapped=mapPath(path);
                if(mapped is null && !keepPaths.Contains(path))
                {destination.Set(entry.Name,EnvValueKind.Unset,null);required.Add(entry.Name);continue;}
                value=mapped??path;
            }
            destination.Set(entry.Name,entry.Kind==EnvValueKind.Empty ? EnvValueKind.Empty : EnvValueKind.Value,value);
        }
    }
}
