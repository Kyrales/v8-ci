namespace V8Ci.Gui.Security;

public sealed record PolicyExceptions
{
    public string[] AllowedEnv { get; init; } = [];
    public string[] MountRoots { get; init; } = [];
    public string[] SharedLockRoots { get; init; } = [];
}

public sealed record ContinuationPolicySettings
{
    public Dictionary<string, string> ManagedStateRoots { get; init; } = new(StringComparer.Ordinal);
    public string[] CiExportRoots { get; init; } = [];
    public string DurableLockRoot { get; init; } = "";
    public string RunnerInstanceId { get; init; } = "";
    public string ProcessLease { get; init; } = "10m";
    public ulong MaxHandoffBytes { get; init; } = 64 * 1024 * 1024;
    public uint MaxHandoffFiles { get; init; } = 2048;
    public ulong MaxHandoffFileBytes { get; init; } = 16 * 1024 * 1024;
    public string[] ToolPaths { get; init; } = [];
}
