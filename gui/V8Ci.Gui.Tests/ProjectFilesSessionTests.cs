using System.Runtime.CompilerServices;
using V8Ci.Gui.ProjectFiles;

namespace V8Ci.Gui.Tests;

public sealed class ProjectFilesSessionTests
{
    [Fact]
    public async Task ReopeningReusesCompletedSnapshotAndExplicitRefreshReadsAgain()
    {
        var reads = 0; var branchReads = 0;
        var initial = new ProjectFilesSnapshot("project", [new("dir", "/dir", ProjectFileKind.Directory)]);
        async IAsyncEnumerable<ProjectFilesSnapshot> Read([EnumeratorCancellation] CancellationToken ct)
        { await Task.Yield(); ct.ThrowIfCancellationRequested(); reads++; yield return initial with { Notice = reads.ToString() }; }
        var session = new ProjectFilesSession(initial, Read, (value, node, _) =>
        { branchReads++; Assert.Equal("/dir", node.Path); return Task.FromResult(value with { Notice = "branch" }); });
        await foreach (var _ in session.Observe(default)) { }
        await foreach (var _ in session.Observe(default)) { }
        Assert.Equal(1, reads);
        await foreach (var _ in session.Refresh(default)) { }
        Assert.Equal(2, reads);
        await foreach (var _ in session.RefreshDirectory(initial.Roots[0], default)) { }
        Assert.Equal(1, branchReads); Assert.Equal(2, reads);
        Assert.Equal("branch", session.Snapshot.Notice);
    }

    [Fact]
    public async Task ClosingObserverDoesNotRestartInflightRead()
    {
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reads = 0;
        var initial = new ProjectFilesSnapshot("project", []);
        async IAsyncEnumerable<ProjectFilesSnapshot> Read([EnumeratorCancellation] CancellationToken ct)
        { reads++; entered.SetResult(); await release.Task.WaitAsync(ct); yield return initial with { Notice = "done" }; }
        var session = new ProjectFilesSession(initial, Read, (value, _, _) => Task.FromResult(value));
        await using (var first = session.Observe(default).GetAsyncEnumerator()) { Assert.True(await first.MoveNextAsync()); await entered.Task; }
        release.SetResult();
        await foreach (var _ in session.Observe(default)) { }
        Assert.Equal(1, reads); Assert.Equal("done", session.Snapshot.Notice);
    }
}
