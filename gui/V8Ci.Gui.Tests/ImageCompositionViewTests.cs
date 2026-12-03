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

    [Fact]
    public void ServerChoicesSurviveDraftRecreationAndLocalHistoryExplicitlyClearsSamePath()
    {
        Sta.Run(()=>
        {
            var saved=new RemoteImageInputs{Platform=new("C:/old.run","/srv/old.run"),PlatformVersion="8.5.1.1"};
            var choice=new RemoteImageInputs
            {
                Platform=new(@"C:\same.run","/srv/shared/platform.run"){StorageScope=ServerImageBuild.SoftwareStorageScope},
                PlatformVersion="8.5.2.2",Edt=new(@"C:\same.tar.gz","/srv/shared/edt.tar.gz"){StorageScope=ServerImageBuild.SoftwareStorageScope},
                RunnerServerPath="/srv/shared/v8-runner",RunnerStorageScope=ServerImageBuild.SoftwareStorageScope,
                RunnerRepository="https://example.test/runner.git",RunnerRevision="stable",RunnerCommit=new string('a',40),
                RunnerVersion="1.2.3",RunnerSha256=new string('b',64)
            };
            var view=new ImageCompositionView(new ServersView(),saved,true,serverHistory:()=>[choice]);
            foreach(var label in new[]{"Платформа 1С","EDT","v8-runner"})
            {
                var button=Walk(view).OfType<Button>().Single(item=>AutomationProperties.GetName(item)=="Выбрать на сервере: "+label);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                try{Assert.Single(button.ContextMenu!.Items.Cast<MenuItem>()).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));}
                finally{button.ContextMenu!.IsOpen=false;}
            }
            var draft=view.ReadInputs();
            Assert.Equal(choice.Platform,draft.Platform);Assert.Equal(choice.Edt,draft.Edt);
            Assert.Equal(choice.RunnerServerPath,draft.RunnerServerPath);
            // Back navigation and failed preparation recreate the same draft view.
            for(var attempt=0;attempt<2;attempt++)
            {
                view=new ImageCompositionView(new ServersView(),saved,true,draft,pathHistory:()=>[choice]);
                draft=view.ReadInputs();
                Assert.Equal(choice.Platform,draft.Platform);Assert.Equal(choice.PlatformVersion,draft.PlatformVersion);
                Assert.Equal(choice.Edt,draft.Edt);Assert.Equal(choice.RunnerServerPath,draft.RunnerServerPath);
                Assert.Equal(choice.RunnerCommit,draft.RunnerCommit);Assert.Equal(choice.RunnerSha256,draft.RunnerSha256);
            }
            foreach(var label in new[]{"Платформа 1С","EDT"})
            {
                var button=Walk(view).OfType<Button>().Single(item=>AutomationProperties.GetName(item)=="Сохранённые пути: "+label);
                button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                try
                {
                    var item=button.ContextMenu!.Items.Cast<MenuItem>().Single(item=>((TextBlock)item.Header).Text==
                        (label=="EDT"?choice.Edt!.LocalPath:choice.Platform.LocalPath));
                    item.RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));
                }
                finally{button.ContextMenu!.IsOpen=false;}
            }
            Assert.Equal(choice.Platform.LocalPath,view.ReadInputs().Platform.LocalPath);
            Assert.Null(view.ReadInputs().Platform.ExistingServerPath);
            Assert.Null(view.ReadInputs().Edt!.ExistingServerPath);
        });
    }

    private static IEnumerable<DependencyObject> Walk(DependencyObject value)
    {
        yield return value;
        foreach (var child in LogicalTreeHelper.GetChildren(value).OfType<DependencyObject>())
            foreach (var item in Walk(child)) yield return item;
    }
}
