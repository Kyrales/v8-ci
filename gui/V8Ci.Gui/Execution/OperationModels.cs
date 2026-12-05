using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

public enum OperationKind { Validate, Plan, Run, Continue, Cleanup, Clean, DockerPull, DockerBuild, SeedPreparation, DockerPush, DockerUpdate }
public enum OperationState { Prepared, Starting, Running, Cancelling, Succeeded, Failed, Unknown, Interrupted, Detached }
public enum ComponentBuildPhase { Preparing, Building, Checking, Promoting, Promoted, RollingBack, Finished }
public sealed record ComponentBuildCheckpoint(string WorkspaceDirectory, string CandidateReference, string TargetReference,
    string? OldTargetId, string? CandidateId, ComponentBuildPhase Phase, IReadOnlyList<string> ComponentAliases)
{
    public string? ContextFingerprint { get; init; }
    public string? RuntimeContainerName { get; init; }
    public IReadOnlyDictionary<string, string> ComponentImageIds { get; init; } = new Dictionary<string, string>();
}

public sealed record OperationSnapshot
{
    public Runs.StageSelectionSnapshot? StageSelection { get; }
    public string? GitBranchName { get; init; }
    public string? SonarScannerImageReference { get; init; }
    public Guid Id { get; }
    public ProjectIdentity Project { get; }
    public OperationKind Kind { get; }
    public string Executable { get; }
    public IReadOnlyList<string> Arguments { get; }
    public string WorkingDirectory { get; }
    [JsonIgnore] public IReadOnlyDictionary<string, string> Environment { get; }
    [JsonIgnore] public IReadOnlyList<string> SensitiveValues { get; }
    public IReadOnlyList<string> LockedPaths { get; }
    public IReadOnlyDictionary<string, string?> FileHashes { get; }
    public bool ConfigurationReady { get; }
    public string? DockerImageReference { get; }
    public IReadOnlyList<string> ResourceKeys { get; }
    public string? DockerEndpoint { get; }
    public string? DockerContext { get; }
    public bool CancelProcessTree { get; }

    public OperationSnapshot(Guid id, ProjectIdentity project, OperationKind kind, string executable,
        IReadOnlyList<string> arguments, string workingDirectory,
        IReadOnlyDictionary<string, string> environment, IReadOnlyList<string> lockedPaths, IReadOnlyList<string>? sensitiveValues = null,
        IReadOnlyDictionary<string, string?>? fileHashes = null, bool configurationReady = false, string? dockerImageReference = null,
        IReadOnlyList<string>? resourceKeys = null, string? dockerEndpoint = null, bool cancelProcessTree = false, string? dockerContext = null, Runs.StageSelectionSnapshot? stageSelection = null)
    {
        Id = id; Project = project; Kind = kind; Executable = executable;
        CancelProcessTree = cancelProcessTree;
        DockerContext = dockerContext;
        StageSelection = stageSelection is null ? null : new(stageSelection.Mode, stageSelection.Ids, stageSelection.CatalogFingerprint);
        Arguments = Array.AsReadOnly(arguments.ToArray());
        WorkingDirectory = workingDirectory;
        Environment = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase));
        SensitiveValues = Array.AsReadOnly((sensitiveValues ?? environment.Values.ToArray()).ToArray());
        LockedPaths = Array.AsReadOnly(lockedPaths.ToArray());
        FileHashes = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>(fileHashes ?? new Dictionary<string, string?>(), StringComparer.OrdinalIgnoreCase));
        ConfigurationReady = configurationReady;
        DockerImageReference = dockerImageReference;
        ResourceKeys = Array.AsReadOnly((resourceKeys ?? []).ToArray());
        DockerEndpoint = dockerEndpoint;
    }
    public OperationSnapshot WithOperation(Guid id, OperationKind? kind = null) => new(id, Project, kind ?? Kind, Executable, Arguments,
        WorkingDirectory, Environment, LockedPaths, SensitiveValues, FileHashes, ConfigurationReady, DockerImageReference, ResourceKeys, DockerEndpoint, CancelProcessTree, DockerContext, StageSelection) { GitBranchName = GitBranchName, SonarScannerImageReference = SonarScannerImageReference };
}

public sealed record OperationRecord(Guid Id, ProjectIdentity Project, OperationKind Kind,
    string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory,
    IReadOnlyList<string> LockedPaths, int? ProcessId, DateTimeOffset? ProcessCreationTime,
    string? ExecutableIdentity, Guid? RunId, string? RunRoot, string? DockerContext,
    string? DockerEndpoint, OperationState State, DateTimeOffset CreatedAt)
{
    public Guid? BuildOperationId {get;init;}
    public string? PublishedDigest {get;init;}
    public string? GitBranchName { get; init; }
    public IReadOnlyList<string> ResourceKeys { get; init; } = [];
    public string Pipeline { get; init; } = "";
    public int? ExitCode { get; init; }
    public string? AllureUrl { get; init; }
    public string? ConfigurationPath { get; init; }
    public string? DockerImageId { get; init; }
    public string? DockerImageReference { get; init; }
    public ComponentBuildCheckpoint? ComponentBuild { get; init; }
    public string? DockerExecutable { get; init; }
}
