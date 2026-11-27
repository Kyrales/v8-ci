using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Threading;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class ImageRegistryEditorTests
{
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
            Assert.Equal("local",panel.Children.OfType<TextBox>().Single().Text);
            panel.Children.OfType<TextBox>().Single().Text="https://registry.example:5443/";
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
