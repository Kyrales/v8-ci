using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Shell;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ProjectImportTests
{
    [Fact]
    public async Task OneClickSavesUnknownFieldsWithoutReviewAndWithoutDirtyDraft()
    {
        var root=Directory.CreateTempSubdirectory("one-click-copy-").FullName;
        var source=Path.Combine(root,"source");var target=Path.Combine(root,"target");var state=Path.Combine(root,"state");
        Directory.CreateDirectory(source);Directory.CreateDirectory(target);
        await File.WriteAllTextAsync(Path.Combine(source,"v8ci.yaml"),"version: 2\nunknown: keep-me\ninfobase: {type: file}\npipelines: {}\n");
        var shell=new ShellViewModel(operations:new OperationRegistry(Path.Combine(state,"service","operations")),projectCopyRoot:state);
        try
        {
            Assert.True(await shell.SelectProjectAsync(ProjectCatalog.Resolve(target),default));
            var model=new ImportSettingsViewModel(shell);
            Sta.Run(()=>
            {
                var window=new ImportSettingsView(model);
                try
                {
                    var button=(Button)window.FindName("CopyButton");
                    var panel=(FrameworkElement)window.Content;panel.Measure(new Size(760,340));panel.Arrange(new Rect(0,0,760,340));panel.UpdateLayout();
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.DataBind);
                    Assert.False(model.CanAct);Assert.False(button.IsEnabled);
                    model.SourceRepository=source;
                    System.Windows.Threading.Dispatcher.CurrentDispatcher.Invoke(()=>{},System.Windows.Threading.DispatcherPriority.DataBind);
                    Assert.True(button.IsEnabled);
                }
                finally{window.Close();}
            });
            shell.ResolveDirty=(_,_)=>throw new Exception("Copy must not ask about drafts");
            shell.ReviewPolicy=_=>throw new Exception("Copy must not ask for policy review");
            Assert.True(await model.CopyAsync(default),model.Status);
            Assert.True(model.IsCompleted);Assert.Equal("Закрыть",model.ActionLabel);Assert.True(model.CanAct);
            Assert.Contains("keep-me",await File.ReadAllTextAsync(Path.Combine(target,"v8ci.yaml")));
            Assert.False(shell.Documents!.IsDirty);
            Assert.Empty(shell.ImportDiagnostics);
            Assert.True(File.Exists(Path.Combine(target,"v8-ci-transfer-report.md")));
            Sta.Run(()=>
            {
                var window=new ImportSettingsView(model);
                try
                {
                    var content=(FrameworkElement)window.Content;content.Measure(new Size(760,340));content.Arrange(new Rect(0,0,760,340));content.UpdateLayout();
                    var buttons=Children(content).OfType<Button>().Select(button=>button.Content?.ToString()).ToArray();
                    Assert.Contains("Закрыть",buttons);Assert.DoesNotContain("Применить черновики",buttons);
                    Assert.Empty(Children(window).OfType<CheckBox>());Assert.Empty(Children(window).OfType<ComboBox>());
                    Assert.Empty(Children(window).OfType<Expander>());
                }
                finally{window.Close();}
            });
        }
        finally{shell.DisposeOperations();Directory.Delete(root,true);}
    }
    private static IEnumerable<DependencyObject> Children(DependencyObject root)
    {for(var i=0;i<VisualTreeHelper.GetChildrenCount(root);i++){var child=VisualTreeHelper.GetChild(root,i);yield return child;foreach(var nested in Children(child))yield return nested;}}
}
