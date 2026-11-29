using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ImageCompositionViewTests
{
    [Fact]
    public void LocalCompositionHasNoServerPathsAndKeepsValuesAcrossModes()
    {
        Sta.Run(() =>
        {
            var saved = new RemoteImageInputs { Base = new("C:/source/base.dt"), Platform = new("C:/source/platform.zip"),
                Edt = new("C:/source/edt.tar.gz"), PlatformVersion = "8.5.4.2072", EdtVersion = "2026.2.2" };
            var view = new ImageCompositionView(new ServersView(), saved, false);
            Assert.DoesNotContain(Walk(view).OfType<TextBlock>(), value => value.Text == "На сервере");
            Assert.Equal(saved.Platform.LocalPath, view.ReadInputs().Platform.LocalPath);
            Assert.Equal(saved.Base.LocalPath, view.ReadInputs().Base.LocalPath);
            var edtMode = Walk(view).OfType<ComboBox>().Single(value => AutomationProperties.GetName(value) == "Источник EDT");
            edtMode.SelectedIndex = 2;
            Assert.Null(view.ReadInputs().Edt);
            edtMode.SelectedIndex = 1;
            Assert.Equal(saved.Edt.LocalPath, view.ReadInputs().Edt!.LocalPath);
            Assert.Equal("2026.2.2", view.ReadInputs().EdtVersion);
        });
    }

    [Fact]
    public void SshCompositionRetainsServerPathRowsAndExistingInputIdentity()
    {
        Sta.Run(() =>
        {
            var saved = new RemoteImageInputs { Base = new("C:/source/base.dt", "/srv/v8-ci/base.dt"),
                Platform = new("C:/source/platform.run", "/srv/v8-ci/platform.run"), PlatformVersion = "8.5.4.2072" };
            var view = new ImageCompositionView(new ServersView(), saved, true);
            Assert.Contains(Walk(view).OfType<TextBlock>(), value => value.Text == "На сервере");
            Assert.Equal("/srv/v8-ci/base.dt", view.ReadInputs().Base.ExistingServerPath);
            Assert.Equal("/srv/v8-ci/platform.run", view.ReadInputs().Platform.ExistingServerPath);
        });
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject value)
    {
        yield return value;
        foreach (var child in LogicalTreeHelper.GetChildren(value).OfType<DependencyObject>())
            foreach (var item in Walk(child)) yield return item;
    }
}
