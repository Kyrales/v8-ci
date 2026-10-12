using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Shell;

public sealed partial class ShellViewModel
{
    private bool refreshingBranch;
    public string? GitBranchName { get; private set; }
    public bool HasGitBranch => !string.IsNullOrEmpty(GitBranchName);
    public async Task RefreshGitBranchAsync()
    {
        if (refreshingBranch || SelectedProject is not { } project) return;
        refreshingBranch = true;
        try
        {
            var branch = await GitBranch.ReadAsync(project.RepositoryPath);
            if (SelectedProject?.Id != project.Id) return;
            GitBranchName = branch; Changed(nameof(GitBranchName)); Changed(nameof(HasGitBranch));
        }
        finally { refreshingBranch = false; }
    }
}
