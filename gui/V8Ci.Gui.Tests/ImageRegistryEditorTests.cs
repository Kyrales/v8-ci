using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ImageRegistryEditorTests
{
    [Fact]
    public async Task WorkingTagLocksPublicationAndExplainsWhy()
    {
        await Sta.RunAsync(() =>
        {
            var view=new ImageRegistryEditor("Образ","registry.example","/project:tag",_=>Task.CompletedTask);
            view.SetReference("registry.example","/project:tag",requirePublication:true);
            Assert.True(view.Publication.IsChecked);
            Assert.False(view.Publication.IsEnabled);
            var reason=Assert.IsType<TextBlock>(Assert.IsType<DockPanel>(view.Children[^1]).Children[1]);
            Assert.Equal(Visibility.Visible,reason.Visibility);
            Assert.Contains("Тег используется в GitLab CI",reason.Text);
            view.SetReference("registry.example","/project:other");
            Assert.True(view.Publication.IsEnabled);
            Assert.False(view.Publication.IsChecked);
            Assert.Equal(Visibility.Collapsed,reason.Visibility);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task PublicationIsDisabledForLocalAndResetWhenDestinationChanges()
    {
        await Sta.RunAsync(()=>
        {
            var view=new ImageRegistryEditor("Образ","local","/project:tag",_=>Task.CompletedTask);
            Assert.False(view.Publication.IsEnabled);
            view.SetReference("registry.example","/project:tag");
            Assert.True(view.Publication.IsEnabled);
            view.Publication.IsChecked=true;
            view.SetReference("other.example","/project:tag");
            Assert.False(view.Publication.IsChecked);
            view.SetReference("local","/project:tag");
            Assert.False(view.Publication.IsEnabled);
            return Task.CompletedTask;
        });
    }

    [Fact]
    public async Task KnownRegistriesAreSelectableAndManualInputIsPreserved()
    {
        await Sta.RunAsync(()=>
        {
            var view=new ImageRegistryEditor("Образ","local","/project:tag",_=>Task.CompletedTask);
            view.SetKnownRegistries(["registry.example","registry.example"]);
            var editor=view.Children.OfType<StackPanel>().Single().Children.OfType<ComboBox>().Single();
            Assert.True(editor.IsEditable);
            Assert.Equal(new[]{"local","registry.example"},editor.ItemsSource.Cast<string>());
            editor.Text="manual.example";
            view.SetKnownRegistries(["other.example"]);
            Assert.Equal("manual.example",editor.Text);
            Assert.Equal(new[]{"local","other.example"},editor.ItemsSource.Cast<string>());
            return Task.CompletedTask;
        });
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task OnlyTheRegistryPrefixChangesAndCallbackFailuresAreShown(bool fail)
    {
        await Sta.RunAsync(async()=>
        {
            string? saved=null;
            var view=new ImageRegistryEditor("Итоговый образ","local","/project:8.5.1_no-edt_dt",value=>
            {
                if(fail)throw new TimeoutException("Сервер не ответил");
                saved=value;return Task.CompletedTask;
            });
            var text=view.Children.OfType<TextBlock>().Single(item=>item.Inlines.OfType<Hyperlink>().Any());
            text.Inlines.OfType<Hyperlink>().Single().RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
            var panel=view.Children.OfType<StackPanel>().Single();
            Assert.Equal("local",panel.Children.OfType<ComboBox>().Single().Text);
            panel.Children.OfType<ComboBox>().Single().Text="https://registry.example:5443/";
            panel.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
            if(fail)
            {
                Assert.Null(saved);Assert.Equal(Visibility.Visible,panel.Visibility);
                Assert.Contains(view.Children.OfType<TextBlock>(),item=>item.Text=="Сервер не ответил");
            }
            else
            {
                Assert.Equal("registry.example:5443",saved);Assert.Equal(Visibility.Collapsed,panel.Visibility);
                Assert.Equal("registry.example:5443",text.Inlines.OfType<Hyperlink>().Single().Inlines.OfType<Run>().Single().Text);
                Assert.Equal("/project:8.5.1_no-edt_dt",text.Inlines.OfType<Run>().Single().Text);
            }
        });
    }
}
