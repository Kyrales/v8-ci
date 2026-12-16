using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class SavedImagePathsTests
{
    [Fact]
    public async Task ReadsAllLocalProjectsAndSshCompositionsWithoutWritingPreferences()
    {
        var root = Directory.CreateTempSubdirectory("saved-image-paths-").FullName;
        try
        {
            var local = new LocalImageSettingsStore(root); var servers = new ServerProfileStore(root);
            var first = new RemoteImageInputs { Platform = new(@"C:\distr\one.zip"), PlatformVersion = "8.5.1.1621", Base = new(@"C:\bases\one.dt") };
            var second = first with { Platform = new(@"C:\distr\two.run") };
            await local.SaveAsync(new("one", Path.Combine(root,"one","v8ci.yaml")), new(first, []), default);
            await local.SaveAsync(new("two", Path.Combine(root,"two","v8ci.yaml")), new(second, []), default);
            servers.Save([new() { ImageInputs = first with { Platform = new(@"c:/distr/ONE.zip", "/srv/one.run") },
                PendingImageInputs = first with { Platform = new(@"C:\distr\three.zip") } }]);
            var scoped=servers.Load(new LocalProjectKey("scoped",Path.Combine(root,"scoped.yaml"))).ToArray();
            scoped[0]=scoped[0] with {ImageInputs=first with {Platform=new(@"C:\distr\scoped.run")}}; servers.Save(scoped);
            var before = File.ReadAllBytes(Path.Combine(root,"local-images.json"));
            var result = SavedImagePaths.Collect(SavedImagePaths.Read(local, servers), ImageInputKind.Platform);
            Assert.Equal(4, result.Count);
            Assert.DoesNotContain(result, item => item.Path.StartsWith("/srv"));
            Assert.Equal(before, File.ReadAllBytes(Path.Combine(root,"local-images.json")));
        }
        finally { Directory.Delete(root,true); }
    }

    [Fact]
    public void PathsAreUniquePerComponentAndKeepTheFirstAssociatedVersion()
    {
        var first = new RemoteImageInputs { Base = new(@"C:\base.dt"), Platform = new(@"C:\distr\..\platform.zip"),
            Edt = new(@"\\host\share\EDT.tar.gz"), PlatformVersion = "8.5.4.2072", EdtVersion = "2026.2.2" };
        var second = first with { Platform = new(@"c:/PLATFORM.zip"), PlatformVersion = "old", Edt = new(@"\\HOST\share\edt.tar.gz") };
        var invalid = new RemoteImageInputs { Base = new(""), Platform = new("relative.zip"), Edt = new("/srv/edt.tar.gz") };
        Assert.Equal("8.5.4.2072", Assert.Single(SavedImagePaths.Collect([first, second, invalid], ImageInputKind.Platform)).Version);
        Assert.Equal("2026.2.2", Assert.Single(SavedImagePaths.Collect([first, second, invalid], ImageInputKind.Edt)).Version);
        Assert.Equal(@"C:\base.dt", Assert.Single(SavedImagePaths.Collect([first, second, invalid], ImageInputKind.Base)).Path);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void LocalAndSshFormsChooseSavedPathVersionAndBaseFormat(bool ssh)
    {
        Sta.Run(() =>
        {
            var inputs = new RemoteImageInputs { BaseFormat = RemoteBaseFormat.File, Base = new(@"C:\ib\1Cv8.1CD", "/srv/old/1Cv8.1CD"),
                BaseLogin = "Администратор",
                Platform = new(@"C:\distr\platform.zip", "/srv/platform.run"), PlatformVersion = "8.5.4.2072",
                Edt = new(@"C:\distr\edt.tar.gz", "/srv/edt.tar.gz"), EdtVersion = "2026.2.2",
                RunnerFilePath = @"C:\distr\v8-runner.tar.gz", RunnerVersion = "0.19.14", RunnerServerPath = "/srv/v8-runner" };
            var calls = 0;
            var view = new ImageCompositionView(new ServersView(), null, ssh, draft: new() { Platform = new(@"C:\unsaved.zip") },
                pathHistory: () =>
                {
                    calls++;
                    return [inputs, inputs, inputs with { BaseFormat = RemoteBaseFormat.Dump, Base = new(@"C:\base.dt") }];
                });
            var mode = CurrentPcServersViewTests.Walk(view).OfType<ComboBox>()
                .Single(item => AutomationProperties.GetName(item) == "Источник базы");
            var baseButton = CurrentPcServersViewTests.Walk(view).OfType<Button>()
                .Single(item => AutomationProperties.GetName(item) == "Сохранённые пути: Исходная база");
            Assert.Equal(0, calls);
            var basePath = Assert.IsType<DockPanel>(baseButton.Parent).Children.OfType<TextBox>().Single();
            Assert.Equal("Выгрузка базы|*.dt", basePath.Tag);
            baseButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            var dumpMenu = baseButton.ContextMenu!;
            var dump = Assert.Single(dumpMenu.Items.Cast<MenuItem>());
            Assert.Equal(@"C:\base.dt", Assert.IsType<TextBlock>(dump.Header).Text);
            dump.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
            dumpMenu.IsOpen = false;
            Assert.Equal(RemoteBaseFormat.Dump, view.ReadInputs().BaseFormat);
            mode.SelectedIndex = 2;
            Assert.Equal("Файловая база|1Cv8.1CD", basePath.Tag);
            view.BasePassword.Password = "old";
            foreach (var label in new[] { "Исходная база", "Платформа 1С", "EDT", "v8-runner" })
            {
                var button = CurrentPcServersViewTests.Walk(view).OfType<Button>().Single(item => AutomationProperties.GetName(item) == "Сохранённые пути: " + label);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                var menu = button.ContextMenu!;
                try
                {
                    var item = Assert.Single(menu.Items.Cast<MenuItem>());
                    var text = Assert.IsType<TextBlock>(item.Header).Text;
                    Assert.DoesNotContain("unsaved", text); Assert.DoesNotContain("/srv", text);
                    if (label == "Исходная база") Assert.Contains("логин: Администратор", text);
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
                finally { menu.IsOpen = false; }
            }
            var selected = view.ReadInputs();
            Assert.Equal(inputs.Base.LocalPath, selected.Base.LocalPath); Assert.Equal(RemoteBaseFormat.File, selected.BaseFormat);
            Assert.Equal(inputs.BaseLogin, selected.BaseLogin);
            Assert.Empty(view.BasePassword.Password);
            Assert.Equal(inputs.Platform.LocalPath, selected.Platform.LocalPath); Assert.Equal(inputs.PlatformVersion, selected.PlatformVersion);
            Assert.Equal(inputs.Edt.LocalPath, selected.Edt!.LocalPath); Assert.Equal(inputs.EdtVersion, selected.EdtVersion);
            Assert.Null(selected.Base.ExistingServerPath); Assert.Null(selected.Platform.ExistingServerPath); Assert.Null(selected.Edt.ExistingServerPath);
            Assert.Equal(inputs.RunnerFilePath, selected.RunnerFilePath);
            Assert.Null(selected.RunnerServerPath);
            Assert.Null(selected.RunnerSha256);
            Assert.Equal(5, calls);
        });
    }
}
