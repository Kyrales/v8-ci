namespace V8Ci.Gui.Docker;

public sealed record DockerContextInput(string SourcePath, string TargetPath);

public sealed record DockerBuildSettings
{
    public string Method { get; init; } = "generated";
    public string DockerfilePath { get; init; } = ".v8-ci/docker/Dockerfile";
    public string DockerignorePath { get; init; } = "";
    public string ContextDirectory { get; init; } = ".v8-ci/docker/context";
    public IReadOnlyList<DockerContextInput> ContextInputs { get; init; } = [];
    public string Registry { get; init; } = "";
    public string Repository { get; init; } = "";
    public string Tag { get; init; } = "latest";
    public string BaseImage { get; init; } = "ubuntu:22.04";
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
    public bool PullBase { get; init; }
    public bool ApplyAfterBuild { get; init; }
}
