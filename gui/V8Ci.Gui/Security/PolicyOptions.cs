namespace V8Ci.Gui.Security;

public sealed record SonarMountGrant(string Endpoint, string Root)
{
    internal void Validate()
    {
        if (string.IsNullOrWhiteSpace(Endpoint) || Endpoint.Any(char.IsControl) ||
            !Uri.TryCreate(Endpoint, UriKind.Absolute, out var endpoint) || endpoint.UserInfo.Contains(':') ||
            string.IsNullOrEmpty(Root) || !Root.StartsWith('/') || Root.StartsWith("//", StringComparison.Ordinal) ||
            Root.Any(c => char.IsControl(c) || c is '\\' or ':' or ',') || Root.Split('/').Any(c => c is "." or ".."))
            throw new InvalidOperationException("Проверьте endpoint и абсолютный Linux-путь разрешения SonarScanner.");
    }
}

public sealed record PolicyExceptions
{
    public string[] AllowedEnv { get; init; } = [];
    public string[] MountRoots { get; init; } = [];
    public string[] SharedLockRoots { get; init; } = [];
    public SonarMountGrant[] SonarMounts { get; init; } = [];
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
