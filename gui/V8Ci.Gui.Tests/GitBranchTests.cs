using System.Diagnostics;
using V8Ci.Gui.Projects;

namespace V8Ci.Gui.Tests;

public sealed class GitBranchTests
{
    [Fact]
    public async Task ReadsBranchAndHidesOrdinaryDirectory()
    {
        var root = System.IO.Directory.CreateTempSubdirectory("v8-ci-branch-").FullName;
        try
        {
            Assert.Null(await GitBranch.ReadAsync(root));
            using var git = Process.Start(new ProcessStartInfo("git")
            {
                WorkingDirectory = root, UseShellExecute = false, CreateNoWindow = true,
                ArgumentList = { "init", "--initial-branch=feature/gui-branch" },
                RedirectStandardOutput = true, RedirectStandardError = true
            })!;
            await git.WaitForExitAsync(); Assert.Equal(0, git.ExitCode);
            Assert.Equal("feature/gui-branch", await GitBranch.ReadAsync(root));
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(root, ".git", "HEAD"), "ref: refs/heads/other-branch\n");
            Assert.Equal("other-branch", await GitBranch.ReadAsync(root));
            await System.IO.File.WriteAllTextAsync(System.IO.Path.Combine(root, ".git", "HEAD"), new string('a', 40) + "\n");
            Assert.Null(await GitBranch.ReadAsync(root));
        }
        finally { System.IO.Directory.Delete(root, true); }
    }
}
