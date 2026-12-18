using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Runs;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class StageLanePanelTests
{
    [Fact]
    public void ReadyStageIsShownAsWaiting()
    {
        Assert.Equal("Ожидает", new StageNode("va", null, "Vanessa", "ready", 0, null).StatusText);
    }

    [Theory]
    [InlineData(1000, true)]
    [InlineData(600, false)]
    public void ParallelLanesAdaptToAvailableWidth(double width, bool sideBySide)
    {
        Sta.Run(() =>
        {
            var panel = new StageLanePanel();
            foreach (var node in new[] {
                new StageNode("prepare", null, "Подготовка", "succeeded", 1, 100),
                new StageNode("yaxunit", "tests", "YAxUnit", "running", 1, null),
                new StageNode("va", "tests", "Vanessa", "running", 1, null),
                new StageNode("report", null, "Отчеты Allure", "waiting", 0, null) })
                panel.Children.Add(new Border { Height = 100, DataContext = node });
            panel.Measure(new Size(width, double.PositiveInfinity));
            panel.Arrange(new Rect(0, 0, width, panel.DesiredSize.Height));
            var first = ((FrameworkElement)panel.Children[1]).TransformToAncestor(panel).Transform(new Point());
            var second = ((FrameworkElement)panel.Children[2]).TransformToAncestor(panel).Transform(new Point());
            Assert.Equal(sideBySide, first.Y == second.Y);
            Assert.Equal(sideBySide, second.X > first.X);
            Assert.Equal(width, panel.Children[3].RenderSize.Width);
        });
    }
}
