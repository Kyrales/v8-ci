using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Shell;

public sealed partial class ShellViewModel
{
    private Task? branchRefresh;
    public string? GitBranchName { get; private set; }
    public bool HasGitBranch => !string.IsNullOrEmpty(GitBranchName);
    public Task RefreshGitBranchAsync()
    {
        if (branchRefresh is { IsCompleted: false }) return branchRefresh;
        if (SelectedProject is not { } project) return Task.CompletedTask;
        return branchRefresh = RefreshBranchAsync(project);
    }

    private async Task RefreshBranchAsync(ProjectIdentity project)
    {
        var branch = await GitBranch.ReadAsync(project.RepositoryPath);
        if (SelectedProject?.Id != project.Id) return;
        GitBranchName = branch; Changed(nameof(GitBranchName)); Changed(nameof(HasGitBranch));
    }
}
