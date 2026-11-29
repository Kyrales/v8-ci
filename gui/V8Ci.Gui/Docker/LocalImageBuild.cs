using System.IO;
using System.Text;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed record LocalBuildTarget(LocalProjectKey Project, string? Profile, LocalDesktopInfo Desktop,
    OperationSnapshot Owner, string FinalReference, string? OldFinalImageId)
{
    public LocalImageBinding? OriginalBinding { get; init; }
}
public sealed record LocalBuildProgress(string Stage, string Message, long? Bytes = null, long? TotalBytes = null);
public sealed record LocalApplyResult(bool Applied, bool Uncertain, string Message);
public sealed record LocalImageBuildResult(DockerImage? Candidate, string FinalReference, bool Verified, bool Uncertain,
    string? Error, TimeSpan Duration)
{
    public LocalApplyResult? Application { get; init; }
}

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
