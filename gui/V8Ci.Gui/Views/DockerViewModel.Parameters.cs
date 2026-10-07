using System.IO;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Views;

public sealed partial class DockerViewModel
{
    private EnvironmentWorkspace? buildEnvironment;
    private async Task<EnvironmentWorkspace> LoadBuildEnvironmentAsync(CancellationToken ct,string? root=null)
    {
        if(buildEnvironment is not null)return buildEnvironment;
        var source=documents;
        var loaded=await BuildEnvironmentWorkspace.LoadAsync(source,root??buildEnvironmentRoot,ct);
        if(!ReferenceEquals(source,documents))throw new IOException("Выбранный проект изменился.");
        if(loaded.Source!=EnvironmentSource.Protected)throw new IOException("Параметры сборки должны храниться в защищённом хранилище.");
        return buildEnvironment=loaded;
    }
    public async Task<EnvironmentEditorViewModel?> CreateBuildParametersEditorAsync(CancellationToken ct,string? root=null)
    {
        if(!InputsEditable || !(IsLegacyScript || IsComponentsMode))return null;
        busy=true;Error=null;ResetScriptReview();StateChanged();
        try
        {
            var source=documents;var build=Build.Snapshot(context,BuildMethod);
            var workspace=await LoadBuildEnvironmentAsync(ct,root);
            if(workspace.Current.Entries.Count==0)
            {
                var values=new Dictionary<string,string>(StringComparer.Ordinal)
                {
                    ["ONEC_VERSION"]=build.OnecVersion,["EDT_VERSION"]=build.EdtVersion,
                    ["DOCKER_REGISTRY_URL"]=build.Registry,["CI_IMAGE_NAME"]=build.Repository,
                    ["CI_PROJECT_NAME"]=build.ProjectName.Length==0 ? Path.GetFileName(source.Project.RepositoryPath) : build.ProjectName,
                    ["BASE_IB_PATH"]=build.SeedPath,["ServerMode1C"]=build.SeedMode=="server" ? "true" : "false",
                    ["V8_RUNNER_REV"]=build.RunnerRevision
                };
                if(IsCustomScript || IsComponentsMode)values.Clear();
                if(!IsComponentsMode && build.BuildEnvironmentPath.Length!=0)
                {
                    var reviewed=await new ScriptAdapter().ReviewAsync(source.Project,build.BuildEnvironmentPath,ct);
                    var parsed=EnvDocument.Parse(reviewed.Text);
                    if(!parsed.IsValid)throw new IOException("Исправьте файл параметров сборки.");
                    foreach(var entry in parsed.Entries)
                    {
                        if(!IsCustomScript && !ScriptAdapter.IsKnownLegacyParameter(entry.Name))throw new IOException("Неизвестный параметр сборки.");
                        values[entry.Name]=parsed[entry.Name]??"";
                    }
                }
                if(!ReferenceEquals(source,documents))throw new IOException("Выбранный проект изменился.");
                foreach(var (name,value) in values)
                    workspace.Set(name,IsBuildCredential(name) || IsCustomScript && build.BuildEnvironmentPath.Length!=0 ? EnvValueKind.SecretReference : EnvValueKind.Value,value);
                foreach(var name in new[]{"ServerUser1C","ServerPassword1C","ONEC_USERNAME","ONEC_PASSWORD","DOCKER_LOGIN","DOCKER_PASSWORD"})
                    if(!values.ContainsKey(name))workspace.Set(name,EnvValueKind.Unset,null);
            }
            return new(workspace,source,new Dictionary<string,string>(),includeProjectBindings:false);
        }
        catch(Exception error) when(error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException)
        {Error="Не удалось открыть параметры сборки. Проверьте выбранный файл.";return null;}
        finally{busy=false;StateChanged();}
    }
    internal static bool IsBuildCredential(string name)=>ScriptAdapter.IsLegacyCredential(name);
    private DockerBuildSettings WithBuildParameters(DockerBuildSettings build)
    {
        if(buildEnvironment is null)return build;
        var values=buildEnvironment.Current.Entries.Where(entry=>entry.Kind!=EnvValueKind.Unset)
            .ToDictionary(entry=>entry.Name,entry=>buildEnvironment.ReadValue(entry.Name)??"",StringComparer.Ordinal);
        var secrets=buildEnvironment.Current.Entries.Where(entry=>entry.Kind==EnvValueKind.SecretReference)
            .Select(entry=>buildEnvironment.ReadValue(entry.Name)??"").Where(value=>value.Length!=0).ToArray();
        return build with{BuildParameters=values,BuildSensitiveValues=secrets};
    }
}
