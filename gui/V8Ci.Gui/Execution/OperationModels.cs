using System.Collections.ObjectModel;
using System.Text.Json.Serialization;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Execution;

public enum OperationKind { Validate, Plan, Run, Continue, Cleanup, Clean, DockerPull, DockerBuild }
public enum OperationState { Prepared, Starting, Running, Cancelling, Succeeded, Failed, Unknown }

public sealed record OperationSnapshot
{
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

    public OperationSnapshot(Guid id, ProjectIdentity project, OperationKind kind, string executable,
        IReadOnlyList<string> arguments, string workingDirectory,
        IReadOnlyDictionary<string, string> environment, IReadOnlyList<string> lockedPaths, IReadOnlyList<string>? sensitiveValues = null,
        IReadOnlyDictionary<string, string?>? fileHashes = null, bool configurationReady = false, string? dockerImageReference = null)
    {
        Id = id; Project = project; Kind = kind; Executable = executable;
        Arguments = Array.AsReadOnly(arguments.ToArray());
        WorkingDirectory = workingDirectory;
        Environment = new ReadOnlyDictionary<string, string>(new Dictionary<string, string>(environment, StringComparer.OrdinalIgnoreCase));
        SensitiveValues = Array.AsReadOnly((sensitiveValues ?? environment.Values.ToArray()).ToArray());
        LockedPaths = Array.AsReadOnly(lockedPaths.ToArray());
        FileHashes = new ReadOnlyDictionary<string, string?>(new Dictionary<string, string?>(fileHashes ?? new Dictionary<string, string?>(), StringComparer.OrdinalIgnoreCase));
        ConfigurationReady = configurationReady;
        DockerImageReference = dockerImageReference;
    }
}

public sealed record OperationRecord(Guid Id, ProjectIdentity Project, OperationKind Kind,
    string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory,
    IReadOnlyList<string> LockedPaths, int? ProcessId, DateTimeOffset? ProcessCreationTime,
    string? ExecutableIdentity, Guid? RunId, string? RunRoot, string? DockerContext,
    string? DockerEndpoint, OperationState State, DateTimeOffset CreatedAt);
