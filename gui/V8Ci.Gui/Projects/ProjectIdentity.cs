using System.IO;

namespace V8Ci.Gui.Projects;

public sealed record ProjectIdentity(string Id, string RepositoryPath)
{
    public string Name => Path.GetFileName(Path.TrimEndingDirectorySeparator(RepositoryPath));
}
