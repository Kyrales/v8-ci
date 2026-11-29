using System.IO;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class CurrentPcImageProgressTests
{
    [Fact]
    public void LocalProgressHasNoTransferAndKnownBytesOnlyShowPercentage()
    {
        Sta.Run(() =>
        {
            var view = new RemoteImageBuildProgressView("local/project:8.5.4.2072_no-edt_dt", local: true);
            view.LocalProgress(new("prepare", "Загрузка v8-runner", 25, 100));
            var texts = CurrentPcServersViewTests.Walk(view).OfType<TextBlock>().Select(value => value.Text).ToArray();
            Assert.DoesNotContain(texts, text => text.Contains("сервер", StringComparison.OrdinalIgnoreCase) || text.Contains("Передача"));
            var meter = CurrentPcServersViewTests.Walk(view).OfType<ProgressBar>().Single();
            Assert.False(meter.IsIndeterminate); Assert.Equal(25, meter.Value);
            view.LocalProgress(new("build", "Сборка Docker-образа"));
            Assert.True(meter.IsIndeterminate);
            view.Update("complete", "", "succeeded", true);
            view.Elapsed(TimeSpan.FromSeconds(125), true);
            Assert.Equal(100, meter.Value);
            Assert.Contains(CurrentPcServersViewTests.Walk(view).OfType<TextBlock>(), text => text.Text == "Всего: 00:02:05");
        });
    }
}
