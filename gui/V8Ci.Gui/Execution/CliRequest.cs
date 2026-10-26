namespace V8Ci.Gui.Execution;

public abstract record CliRequest;
public sealed record RunSelection(string? Profile, string Pipeline, bool KeepFailedInfobase);
public sealed record StagedOptions(string Through, string? ContextFile = null, string? CiProvider = null,
    string? HandoffIn = null, string? HandoffOut = null);
public sealed record DockerExpectation(string Context, string Endpoint, string? ImageId);
public sealed record ValidateRequest(RunSelection Selection, StagedOptions? Staged = null, DockerExpectation? Docker = null, IReadOnlyList<string>? OnlyStageIds = null) : CliRequest;
public sealed record PlanRequest(string Pipeline, string? Profile, IReadOnlyList<string>? OnlyStageIds = null, bool CatalogOnly = false) : CliRequest;
public sealed record RunRequest(RunSelection Selection, StagedOptions? Staged = null, DockerExpectation? Docker = null, IReadOnlyList<string>? OnlyStageIds = null) : CliRequest;
public sealed record ContinueRequest(StagedOptions Staged, DockerExpectation? Docker = null) : CliRequest;
public sealed record CleanupRequest(Guid RunId, string? RootId = null, DockerExpectation? Docker = null, bool LocalRun = false) : CliRequest;
public sealed record CleanRequest(TimeSpan OlderThan, string? RootId, bool DryRun, Guid? RunId = null, bool LocalRun = false) : CliRequest;
