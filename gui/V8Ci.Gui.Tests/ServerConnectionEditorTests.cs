using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ServerConnectionEditorTests
{
    [Theory]
    [InlineData("Проверить")]
    [InlineData("Сохранить")]
    public async Task InvalidConnectionKeepsEditorFieldsAndCredential(string action)
    {
        var root=Directory.CreateTempSubdirectory("ssh-editor-").FullName;
        try
        {
            await Sta.RunAsync(async()=>
            {
                await File.WriteAllTextAsync(Path.Combine(root,"v8ci.yaml"),"version: 2\npipelines: {ci: []}\n");
                var shell=new ShellViewModel(environmentRoot:Path.Combine(root,"settings"));
                try
                {
                    Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(root),default));
                    var view=new ServersView {DataContext=shell};
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Colors.xaml",UriKind.Relative)});
                    view.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
                    var edit=typeof(ServersView).GetMethod("EditConnection",BindingFlags.Instance|BindingFlags.NonPublic)!;
                    await (Task)edit.Invoke(view,new object[]{new ServerProfile {Name="Draft server",Host="example.test",Port=0},true})!;
                    var panel=(Panel)view.FindName("ContentPanel");
                    var original=panel.Children.Cast<UIElement>().ToArray();
                    var password=original.OfType<PasswordBox>().Single();password.Password="draft-test-secret";
                    var buttons=original.OfType<Panel>().SelectMany(p=>p.Children.OfType<Button>()).ToArray();
                    Assert.Contains(buttons,b=>Equals(b.Content,"Проверить"));
                    Assert.Contains(buttons,b=>Equals(b.Content,"Сохранить"));
                    buttons.Single(b=>Equals(b.Content,action)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    await System.Windows.Threading.Dispatcher.Yield(System.Windows.Threading.DispatcherPriority.ApplicationIdle);
                    Assert.Equal(original,panel.Children.Cast<UIElement>().ToArray());
                    Assert.Equal("draft-test-secret",password.Password);
                    Assert.Contains(original.OfType<TextBox>(),box=>box.Text=="Draft server");
                    Assert.Contains("Порт SSH",((TextBlock)view.FindName("StatusText")).Text);
                }
                finally {shell.DisposeOperations();}
            });
        }
        finally {Directory.Delete(root,true);}
    }
}
