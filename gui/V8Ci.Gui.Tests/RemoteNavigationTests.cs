using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Views;
using System.IO;
using System.Windows;
using System.Windows.Media;

namespace V8Ci.Gui.Tests;

public sealed class RemoteNavigationTests
{
    [Fact]
    public void ServersCanOpenWithoutProject()
    {
        var shell = new ShellViewModel();
        shell.SelectedSection = ShellViewModel.ServersSection;
        Assert.Equal("Серверы", shell.SectionTitle);
        Assert.False(shell.HasProject);
        Assert.False(shell.IsEmpty);
    }

    [Fact]
    public void DisconnectKeepsLocalProjectNavigation()
    {
        var shell = new ShellViewModel();
        shell.SelectedSection = 5;
        shell.SelectedSection = ShellViewModel.ServersSection;
        var profile = new ServerProfile { Name = "Test", Host = "example.test", Username = "ci" };
        shell.OpenRemoteSection(profile, 7);
        Assert.Equal(profile.Id, shell.RemoteServer?.Id);
        Assert.Equal("История", shell.SectionTitle);
        shell.ReturnToLocal();
        Assert.Null(shell.RemoteServer);
        Assert.Equal(5, shell.SelectedSection);
    }

    [Fact]
    public void MainWindowShowsServersWithoutLocalProject()
    {
        var root = Directory.CreateTempSubdirectory().FullName;
        try
        {
            Sta.Run(() =>
            {
                var shell = new ShellViewModel(environmentRoot:root);
                var window = new MainWindow(shell,new ProjectCatalog(Path.Combine(root,"projects.json")))
                { ShowInTaskbar = false, Left = -20000,Top = -20000,WindowStartupLocation = WindowStartupLocation.Manual };
                try
                {
                    window.Show();
                    shell.SelectedSection = ShellViewModel.ServersSection;
                    window.UpdateLayout();
                    Assert.Contains(Walk(window).OfType<ServersView>(),item => item.IsVisible);
                    Assert.DoesNotContain(Walk(window).OfType<RunView>(),item => item.IsVisible);
                }
                finally { window.Close(); }
            });
        }
        finally { Directory.Delete(root,true); }
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject root)
    {
        yield return root;
        for (var index = 0; index < VisualTreeHelper.GetChildrenCount(root); index++)
            foreach (var child in Walk(VisualTreeHelper.GetChild(root,index))) yield return child;
    }
}
