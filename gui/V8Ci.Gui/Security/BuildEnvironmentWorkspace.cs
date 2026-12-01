using System.IO;
using V8Ci.Gui.Configuration;

namespace V8Ci.Gui.Security;

internal static class BuildEnvironmentWorkspace
{
    internal static string DefaultRoot=>V8Ci.Gui.Storage.UserStorage.PathFor("preferences/build-environments");
    internal static Task<EnvironmentWorkspace> LoadAsync(DocumentSet documents,string? root,CancellationToken ct)=>EnvironmentWorkspace.LoadAsync(documents,root??DefaultRoot,ct,useProjectPlainFile:false);
}
