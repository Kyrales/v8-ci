using V8Ci.Gui.ProjectFiles;

namespace V8Ci.Gui.Tests;

public sealed class ProjectFilesTreeTests
{
    private static ProjectFileNode File(string path, long bytes, string? owner = "current") => new(path.Split('/').Last(), path, ProjectFileKind.File)
    { Owner = owner, Bytes = bytes, Measurement = ProjectFileMeasurement.Complete };

    [Fact]
    public void ScopeChangesParentTotalsButSearchPreservesThem()
    {
        var root = new ProjectFileNode("inputs", "/srv/inputs", ProjectFileKind.Directory)
        {
            Children = [File("/srv/inputs/current", 2_000_000), File("/srv/inputs/other", 8_000_000, "other"), File("/srv/inputs/shared", 1_000_000, null)]
        };
        var snapshot = new ProjectFilesSnapshot("current", [root]);
        var current = ProjectFilesTree.Build(snapshot, false);
        Assert.Equal(3_000_000, current.Roots[0].Bytes);
        Assert.Equal(3_000_000, current.TotalBytes);
        Assert.Equal(11_000_000, ProjectFilesTree.Build(snapshot, true).TotalBytes);
        var filtered = ProjectFilesTree.Filter(current.Roots, "CURRENT");
        Assert.Equal(3_000_000, filtered[0].Bytes);
        Assert.Single(filtered[0].Children);
        Assert.Equal(3, ProjectFilesTree.Filter(current.Roots, "inputs")[0].Children.Count + 1);
        Assert.True(ProjectFilesTree.Build(snapshot, true).Roots[0].Children[1].IsOtherProject);
    }

    [Fact]
    public void FullDirectoryMeasurementIncludesUnlistedFilesAndDeduplicatesOverlappingRoots()
    {
        var folder = new ProjectFileNode("run", "/srv/run", ProjectFileKind.Directory)
        {
            Owner = "current", Bytes = 9_000_000, HasDirectMeasurement = true,
            Measurement = ProjectFileMeasurement.Complete, Children = [File("/srv/run/visible", 1_000_000)]
        };
        var alias = File("/srv/run/visible", 1_000_000);
        var tree = ProjectFilesTree.Build(new("current", [folder, alias, folder]), false);
        Assert.Equal(9_000_000, tree.TotalBytes);
        Assert.Equal(9_000_000, tree.Roots[0].Bytes);
    }

    [Theory]
    [InlineData("/srv/run", "/srv/run-backup")]
    [InlineData("C:\\data\\run", "C:\\data\\run-backup")]
    public void SiblingWithSharedNamePrefixDoesNotCauseDescendantToBeCountedTwice(string path, string siblingPath)
    {
        var folder = new ProjectFileNode("run", path, ProjectFileKind.Directory)
        { Bytes = 100, HasDirectMeasurement = true, Measurement = ProjectFileMeasurement.Complete };
        var sibling = folder with { Name = "run-backup", Path = siblingPath, Bytes = 30 };
        var alias = File(path + "/file", 20);
        var parent = new ProjectFileNode("parent", null, ProjectFileKind.Group)
        { Children = [folder, alias, sibling], Measurement = ProjectFileMeasurement.Complete };

        var tree = ProjectFilesTree.Build(new("current", [parent]), false);

        Assert.Equal(130, tree.TotalBytes);
        Assert.Equal(130, tree.Roots[0].Bytes);
        Assert.Equal(ProjectFileMeasurement.Complete, tree.Measurement);
    }

    [Fact]
    public void PartialMeasurementRetainsKnownLowerBoundAndMissingIsNotZero()
    {
        var root = new ProjectFileNode("root", "/srv", ProjectFileKind.Directory)
        {
            Children = [File("/srv/a", 500), new("denied", "/srv/denied", ProjectFileKind.Directory)
            { Measurement = ProjectFileMeasurement.Unavailable }]
        };
        var tree = ProjectFilesTree.Build(new("current", [root]), false);
        Assert.Equal(500, tree.TotalBytes);
        Assert.Equal(ProjectFileMeasurement.Partial, tree.Measurement);
        Assert.Equal(ProjectFileMeasurement.Partial, tree.Roots[0].Measurement);
        Assert.Contains("неполная", tree.Roots[0].SizeText);
    }

    [Fact]
    public void ImagesAreWorkingFirstThenNewestWithAliasesAndWithoutAggregateSize()
    {
        var old = new ProjectFileNode("repo:old", "repo:old", ProjectFileKind.Image)
        { Owner = "current", IsWorkingImage = true, Modified = DateTimeOffset.UnixEpoch, Bytes = 100 };
        var newest = old with { Name = "repo:new", Path = "repo:new", IsWorkingImage = false, Modified = DateTimeOffset.UtcNow };
        var unknown = newest with { Name = "sha256:abc", Path = "sha256:abc", Modified = null };
        var images = new ProjectFileNode("Образы", null, ProjectFileKind.Images) { Children = [unknown, newest, old] };
        var tree = ProjectFilesTree.Build(new("current", [images]), false);
        Assert.Equal(new[] { "repo:old", "repo:new", "sha256:abc" }, tree.Roots[0].Children.Select(node => node.Name));
        Assert.Null(tree.Roots[0].Bytes);
        Assert.Null(tree.TotalBytes);
    }

    [Fact]
    public void PathsAndImageReferencesAreCopiedExactlyAndDescriptionsAreSearchable()
    {
        const string path = "C:\\project with spaces\\build";
        var node = new ProjectFileNode("build", path, ProjectFileKind.Directory)
        { Owner = "current", Description = "Результаты сборки", Children = [File("child", 1)] };
        var tree = ProjectFilesTree.Build(new("current", [node]), false);
        Assert.Equal(path, tree.Roots[0].CopyValue);
        Assert.Single(ProjectFilesTree.Filter(tree.Roots, "результаты")[0].Children);
        Assert.Equal("1,5 МБ", ProjectFilesTree.FormatBytes(1_500_000));
        Assert.Equal("1,5 ГБ", ProjectFilesTree.FormatBytes(1_500_000_000));
    }

    [Fact]
    public void MissingAndPendingDirectoriesKeepTheirState()
    {
        var missing = new ProjectFileNode("build", "C:\\repo\\build", ProjectFileKind.Directory)
        { Measurement = ProjectFileMeasurement.Missing };
        var pending = missing with { Name = "pending", Path = "C:\\repo\\pending", Measurement = ProjectFileMeasurement.Pending };
        var tree = ProjectFilesTree.Build(new("current", [missing, pending]), false);
        Assert.Equal(ProjectFileMeasurement.Missing, tree.Roots[0].Measurement);
        Assert.Equal(ProjectFileMeasurement.Pending, tree.Roots[1].Measurement);
    }

    [Fact]
    public void OtherProjectOwnershipIsInheritedAndWindowsPathsDeduplicateCaseInsensitively()
    {
        var foreign = new ProjectFileNode("other", "C:\\Other", ProjectFileKind.Directory)
        { Owner = "other", Children = [File("C:\\Other\\config.yaml", 20, null)] };
        var snapshot = new ProjectFilesSnapshot("current", [foreign, File("C:\\Shared\\file", 30, null), File("c:\\shared\\file", 30, null)]);
        Assert.Equal(30, ProjectFilesTree.Build(snapshot, false).TotalBytes);
        var expanded = ProjectFilesTree.Build(snapshot, true);
        Assert.True(expanded.Roots[0].Children[0].IsOtherProject);
        Assert.Equal(50, expanded.TotalBytes);
        Assert.False(snapshot.Roots[0].Children[0].IsOtherProject);
    }

    [Fact]
    public void InterruptedDirectoryListingCannotClaimCompleteSizeFromItsFirstPage()
    {
        var folder = new ProjectFileNode("run", "/run", ProjectFileKind.Directory)
        { ChildrenComplete = false, Measurement = ProjectFileMeasurement.Unavailable, Children = [File("/run/a", 200)] };
        var tree = ProjectFilesTree.Build(new("current", [folder]), false);
        Assert.Equal(200, tree.TotalBytes);
        Assert.Equal(ProjectFileMeasurement.Partial, tree.Measurement);
        Assert.Equal(ProjectFileMeasurement.Partial, tree.Roots[0].Measurement);
    }

    [Fact]
    public void CompleteDirectoryWithoutMeasuredBytesStillMakesAggregatePartial()
    {
        var root = new ProjectFileNode("run", "/run", ProjectFileKind.Directory)
        { Children=[File("/run/known",100),new("queued","/run/queued",ProjectFileKind.Directory)
            { Measurement=ProjectFileMeasurement.Complete }] };
        var result=ProjectFilesTree.Build(new("current",[root]),false);
        Assert.Equal(100,result.TotalBytes);
        Assert.Equal(ProjectFileMeasurement.Partial,result.Measurement);
        Assert.Equal(ProjectFileMeasurement.Partial,result.Roots[0].Measurement);
    }

    [Fact]
    public void LargeFlatDirectoryCanBeMeasuredWithinInteractiveDeadline()
    {
        var files=Enumerable.Range(0,20000).Select(index=>File("/build/"+index.ToString("D5"),100)).ToArray();
        var watch=System.Diagnostics.Stopwatch.StartNew();
        var view=ProjectFilesTree.Build(new("current",[new("build","/build",ProjectFileKind.Directory){Children=files}]),false);
        Assert.Equal(2_000_000,view.TotalBytes);
        Assert.True(watch.Elapsed<TimeSpan.FromSeconds(3),"Measuring 20,000 files took "+watch.Elapsed);
    }
}
