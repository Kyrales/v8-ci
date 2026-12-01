using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Projects;

public sealed record ProjectCopyDraftBackup(string Path, byte[] Bytes);
public sealed record ProjectCopyRequest(string SourceRepository, ProjectIdentity Target, string TargetConfigurationPath,
    IReadOnlyList<ProjectCopyDraftBackup> UnsavedDrafts);
public sealed record ProjectCopyIssue(string Code, string? RelativeFile, string? Field, string Action);
internal sealed record ProjectCopyFile(string? SourcePath, string TargetPath, byte[]? Before, byte[]? Desired);
internal sealed record ProjectCopyAdaptation(string RelativeFile, string Field, string Action);
internal sealed record ProjectCopyPlan(ProjectCopyRequest Request, LocalProjectKey SourceKey, LocalProjectKey TargetKey,
    IReadOnlyList<ProjectCopyFile> Files, IReadOnlyDictionary<string,string?> SourceHashes,
    IReadOnlyList<ProjectCopyIssue> Issues, IReadOnlyList<ProjectCopyAdaptation> Adaptations)
{
    internal IReadOnlyList<string> Directories { get; init; }=[];
}
public sealed record ProjectCopyResult(bool Success, string? ReportPath, IReadOnlyList<ProjectCopyIssue> Issues);
