using System.IO;
using System.Text;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Docker;

public sealed class LocalImageBuild
{
    public static string Reference(RemoteImageInputs inputs, string repository)
    {
        ServerImageTarget.ValidateQualifiedRepository(repository);
        var reference = $"{repository}:{inputs.PlatformVersion}_{(inputs.Edt is null ? "no-edt" : inputs.EdtVersion)}_{(inputs.BaseFormat == RemoteBaseFormat.Dump ? "dt" : "1cd")}";
        ComponentImageRecipe.ValidateReference(reference);
        return reference;
    }

    internal static async Task<string> PrepareContextAsync(ProjectIdentity project, RemoteImageInputs inputs,
        string runnerPath, string runnerVersion, CancellationToken ct)
    {
        var recipe = ServerImageBuild.GenerateRecipe(inputs with { ServerWithoutInternet = false }, runnerVersion);
        var settings = new DockerBuildSettings { PlatformDistribution = inputs.Platform.LocalPath,
            EdtDistribution = inputs.Edt?.LocalPath ?? "", RequiresEdt = inputs.Edt is not null,
            RunnerDistribution = runnerPath, RunnerVersion = runnerVersion, SeedPath = inputs.Base.LocalPath,
            SeedMode = inputs.BaseFormat == RemoteBaseFormat.Dump ? "server" : "file" };
        var directory = await BuildContext.PrepareAsync(project, settings, ct).ConfigureAwait(false);
        try
        {
            foreach (var (relative, content) in recipe)
            {
                var path = Path.Combine(directory, relative.Replace('/', Path.DirectorySeparatorChar));
                Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                await File.WriteAllTextAsync(path, content, new UTF8Encoding(false), ct).ConfigureAwait(false);
            }
            return directory;
        }
        catch
        {
            await BuildContext.ClearPreparedAsync(directory, new HashSet<string>(), CancellationToken.None).ConfigureAwait(false);
            throw;
        }
    }
}
