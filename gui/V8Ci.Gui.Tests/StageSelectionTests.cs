using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Tests;

public sealed class StageSelectionTests
{
    private static StageSelectionState Fixture() => new(new StageSelectionCatalog(new string('a', 64), [
        new("v8.prepare", 1, "Подготовка", ""),
        new("v8.syntax", 2, "Синтаксическая проверка", "") { RequiredIds = ["v8.prepare"] },
        new("v8.test.va.1", 3, "VA 1", "") { VaGroupIndex = 0, RequiredIds = ["v8.prepare"] },
        new("v8.test.va.2", 4, "VA 2", "") { VaGroupIndex = 1, RequiredIds = ["v8.prepare"] },
        new("v8.test.va.barrier", 5, "Завершение VA", "") { IsVaBarrier = true },
        new("v8.cleanup", 6, "Очистка", "")
    ]));

    [Fact]
    public void CheckAddsRequiredButUncheckOnlyRemovesThatStage()
    {
        var selection = Fixture(); selection.Clear();
        selection.SetChecked("v8.syntax", true);
        Assert.Equal(new[] { "v8.prepare", "v8.syntax" }, selection.SelectedIds);
        selection.SetChecked("v8.prepare", false);
        Assert.Equal(new[] { "v8.syntax" }, selection.SelectedIds);
        Assert.Contains("Подготовка", selection.ValidationError);
        selection.SetChecked("v8.prepare", true); Assert.Null(selection.ValidationError);
    }

    [Fact]
    public void VaMixedSelectionKeepsOriginalIdsAndDoesNotSelectBarrier()
    {
        var selection = Fixture(); selection.Clear(); selection.SetChecked("v8.test.va.2", true);
        Assert.Null(selection.GetVaSelection("v8.test.va"));
        Assert.DoesNotContain("v8.test.va.barrier", selection.SelectedIds);
        selection.SetVaChecked("v8.test.va", true); Assert.True(selection.GetVaSelection("v8.test.va"));
        selection.SetVaChecked("v8.test.va", false); Assert.False(selection.GetVaSelection("v8.test.va"));
        Assert.Equal(new[] { "v8.prepare" }, selection.SelectedIds);
        Assert.Throws<ArgumentException>(() => selection.SetChecked("v8.test.va.barrier", true));
    }

    [Fact]
    public void SnapshotsCannotBeMutatedAndEmptySelectionIsInvalid()
    {
        var selection = Fixture(); var before = selection.SelectedIds; selection.Clear();
        Assert.NotEmpty(before); Assert.Empty(selection.SelectedIds); Assert.NotNull(selection.ValidationError);
        Assert.Throws<NotSupportedException>(() => ((IList<string>)before)[0] = "changed");
    }
}
