using System.IO;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ImageCompositionViewTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void RunnerRepositoryPresetsApplyBranchOnlyWhenRepositoryChanges(bool ssh)
    {
        Sta.Run(() =>
        {
            var saved = new RemoteImageInputs
            {
                RunnerRepository = "https://github.com/IngvarConsulting/v8-runner-rust.git",
                RunnerRevision = "v0.20.3"
            };
            var view = new ImageCompositionView(new ServersView(), saved, ssh);
            Walk(view).OfType<ComboBox>()
                .Single(box => AutomationProperties.GetName(box) == "Источник v8-runner").SelectedIndex = 1;
            var picker = Walk(view).OfType<Button>()
                .Single(button => AutomationProperties.GetName(button) == "Выбрать репозиторий v8-runner");
            void Select(string name) => picker.ContextMenu.Items.OfType<MenuItem>()
                .Single(item => Equals(item.Header, name)).RaiseEvent(new RoutedEventArgs(MenuItem.ClickEvent));

            Assert.Equal("v0.20.3", view.ReadInputs().RunnerRevision);
            Select("IngvarConsulting");
            Assert.Equal("v0.20.3", view.ReadInputs().RunnerRevision);

            Select("Kyrales");
            Assert.Equal("https://github.com/Kyrales/v8-runner-rust", view.ReadInputs().RunnerRepository);
            Assert.Equal("develop", view.ReadInputs().RunnerRevision);

            Select("IngvarConsulting");
            Assert.Equal("https://github.com/IngvarConsulting/v8-runner-rust", view.ReadInputs().RunnerRepository);
            Assert.Equal("master", view.ReadInputs().RunnerRevision);
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void FileBuildKeepsTheRepositoryChoiceAndRecoversLegacyDefaults(bool ssh)
    {
        Sta.Run(() =>
        {
            var legacy = new RemoteImageInputs { RunnerFilePath = "C:/runner/v8-runner", RunnerRevision = "local-file" };
            var view = new ImageCompositionView(new ServersView(), legacy, ssh);
            ComboBox Mode() => Walk(view).OfType<ComboBox>().Single(item => AutomationProperties.GetName(item) == "Источник v8-runner");
            Mode().SelectedIndex = 1;
            Assert.Equal("https://github.com/Kyrales/v8-runner-rust", view.ReadInputs().RunnerRepository);
            Assert.Equal("develop", view.ReadInputs().RunnerRevision);
            Assert.Null(view.ReadInputs().RunnerFilePath);
            Walk(view).OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Репозиторий").Text = "https://example.test/runner";
            Walk(view).OfType<TextBox>().Single(item => AutomationProperties.GetName(item) == "Версия / ветка").Text = "stable";
            Mode().SelectedIndex = 2;
            var fileBuild = view.ReadInputs();
            Assert.Equal(legacy.RunnerFilePath, fileBuild.RunnerFilePath);
            view = new ImageCompositionView(new ServersView(), fileBuild, ssh);
            Mode().SelectedIndex = 1;
            Assert.Equal("https://example.test/runner", view.ReadInputs().RunnerRepository);
            Assert.Equal("stable", view.ReadInputs().RunnerRevision);
            Assert.Null(view.ReadInputs().RunnerFilePath);
        });
    }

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

    [Theory]
    [InlineData(RemoteBaseFormat.Dump, 1, "C:/source/fresh.dt", "base.dt")]
    [InlineData(RemoteBaseFormat.File, 2, "C:/source/new/1Cv8.1CD", "ib/1Cv8.1CD")]
    public void ReplacingLocalBaseKeepsItsServerDestination(RemoteBaseFormat format, int mode, string fresh, string filename)
    {
        Sta.Run(() =>
        {
            var profile = new ServerProfile { Name = "СППР", ImageRepository = "sppr", ProjectScope = "direct-project" };
            var service = new ServerImageBuild(null!, profile);
            var original = new RemoteImageInputs { BaseFormat = format, Base = new(fresh) };
            var plan = service.Describe(Guid.NewGuid(), original);
            var path = "/srv/v8-ci/inputs/sppr/base/" + filename;
            var saved = original with { Base = new("C:/source/old", path) { StorageScope = plan.StorageScope } };
            var view = new ImageCompositionView(new ServersView(), saved, true);
            var source = Walk(view).OfType<ComboBox>().Single(item => AutomationProperties.GetName(item) == "Источник базы");
            source.SelectedIndex = mode;
            Walk(view).OfType<TextBox>().First(item => AutomationProperties.GetName(item) == "Путь на ПК").Text = fresh;

            var replacement = view.ReadInputs();
            Assert.Equal(fresh, replacement.Base.LocalPath);
            Assert.Null(replacement.Base.ExistingServerPath);
            Assert.Equal(path, service.Preview(Guid.NewGuid(), replacement).BasePath);
            var reopened = new ImageCompositionView(new ServersView(), saved, true, replacement);
            Assert.Equal(path, service.Preview(Guid.NewGuid(), reopened.ReadInputs()).BasePath);

            source.SelectedIndex = 0;
            Assert.Equal(path, view.ReadInputs().Base.ExistingServerPath);
            var keeping = new ImageCompositionView(new ServersView(), saved, true, view.ReadInputs());
            var keepMode = Walk(keeping).OfType<ComboBox>().Single(item => AutomationProperties.GetName(item) == "Источник базы");
            Assert.Equal(0, keepMode.SelectedIndex);
            keepMode.SelectedIndex = mode == 1 ? 2 : 1;
            Assert.Null(keeping.ReadInputs().Base.ExistingServerPath);
            Assert.Null(keeping.ReadInputs().BaseUploadTarget);
        });
    }

    [Fact]
    public void DraftSurvivesRecreationAndLocalHistoryExplicitlyClearsSamePath()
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
            var view=new ImageCompositionView(new ServersView(),saved,true,choice);
            Assert.DoesNotContain(Walk(view).OfType<Button>(),button=>Equals(button.Content,"Выбрать на сервере"));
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
