namespace V8Ci.Gui.Docker;

public sealed record DockerContextInput(string SourcePath, string TargetPath);

public sealed record DockerBuildSettings
{
    // Computed from the runner sources by GUI; never a persisted user switch.
    public bool RequiresEdt { get; init; } = true;
    public const string DefaultBaseImage = "registry.astralinux.ru/library/astra/ubi18@sha256:b62fb94cf64384778d8c0c0da04a06a30f4ad0abbe18de969caf102e34faf065";
    public string Method { get; init; } = "generated";
    public string ComponentPlatformImage { get; init; } = "";
    public string ComponentEdtImage { get; init; } = "";
    public string DesignerPath { get; init; } = "";
    public string DockerfilePath { get; init; } = ".v8-ci/docker/Dockerfile";
    public string DockerignorePath { get; init; } = "";
    public string ContextDirectory { get; init; } = ".v8-ci/docker/context";
    public IReadOnlyList<DockerContextInput> ContextInputs { get; init; } = [];
    public string Registry { get; init; } = "";
    public string Repository { get; init; } = "";
    public string Tag { get; init; } = "latest";
    public string BaseImage { get; init; } = DefaultBaseImage;
    public string OnecVersion { get; init; } = "8.5.1.1522";
    public string EdtVersion { get; init; } = "2026.1.2";
    public IReadOnlyList<string> Packages { get; init; } = [];
    public string RunnerVersion { get; init; } = "";
    public string PlatformDistribution { get; init; } = "";
    public string EdtDistribution { get; init; } = "";
    public string RunnerDistribution { get; init; } = "";
    public string SeedPath { get; init; } = "";
    public string SeedMode { get; init; } = "file";
    public string Context { get; init; } = "";
    public bool NoCache { get; init; }
    public bool RebuildOnecPlatform { get; init; }
    public bool RebuildEdt { get; init; }
    public bool PullBase { get; init; }
    public bool ApplyAfterBuild { get; init; }
    public string ScriptPath { get; init; } = "";
    public string BuildEnvironmentPath { get; init; } = "";
    // Values are frozen from the protected build workspace, never Docker preferences JSON.
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyDictionary<string,string>? BuildParameters { get; init; }
    [System.Text.Json.Serialization.JsonIgnore]
    public IReadOnlyList<string> BuildSensitiveValues { get; init; } = [];
    public string ScriptExecutable { get; init; } = "";
    public string ScriptWorkingDirectory { get; init; } = "";
    public IReadOnlyList<string> ScriptArguments { get; init; } = [];
    // Session-scoped approval of the exact script bytes; never imported or serialized.
    public string? ScriptTrustHash { get; init; }
    public string OnecImagesDirectory { get; init; } = "";
    public string ProjectName { get; init; } = "";
    public string RunnerRevision { get; init; } = "develop";
    public string RunnerRepository { get; init; } = "https://github.com/Kyrales/v8-runner-rust.git";
}
