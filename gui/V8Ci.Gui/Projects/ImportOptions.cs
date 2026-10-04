namespace V8Ci.Gui.Projects;

public sealed record ImportOptions
{
    public string? SourceConfigurationPath { get; init; }
    public IReadOnlyDictionary<string, string> DirectoryMappings { get; init; } = new Dictionary<string, string>();
    public IReadOnlySet<string> KeepExternalPaths { get; init; } = new HashSet<string>();
    public IReadOnlyDictionary<string, string> ReviewedDocumentHashes { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> TestSettingsFormats { get; init; } = new Dictionary<string, string>();
    public IReadOnlyDictionary<string, string> VaPathRoots { get; init; } = new Dictionary<string, string>();
}

public sealed record ImportDocumentReview(string SourcePath, string? TargetPath, string ContentHash, string Status, bool CanChooseFormat = false, string? Format = null);
