using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using V8Ci.Gui.Servers;
using V8Ci.Gui.Views;

namespace V8Ci.Gui.Tests;

public sealed class BaseNameEditorTests
{
    [Theory]
    [InlineData(RemoteBaseFormat.Dump,"base.dt","renamed.dt","/srv/v8-ci/inputs/project/base/base.dt")]
    [InlineData(RemoteBaseFormat.File,"accounting","renamed","/srv/v8-ci/inputs/project/base/accounting/1Cv8.1CD")]
    public void LinkEditsOnlyTheFileOrItsFolderAndCopyTextStaysComplete(RemoteBaseFormat format,string original,string next,string originalPath)
    {
        Sta.Run(()=>
        {
            var text=new TextBlock();var editor=new BaseNameEditor(text,null);var updates=0;
            editor.SetPath(originalPath,format);
            Assert.Equal(originalPath,text.Text);
            var link=Assert.Single(text.Inlines.OfType<Hyperlink>());
            Assert.Equal(original,Assert.Single(link.Inlines.OfType<Run>()).Text);
            editor.Changed=()=>{updates++;editor.SetPath(originalPath.Replace(original,next,StringComparison.Ordinal),format);};
            link.RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
            var panel=Assert.IsType<StackPanel>(editor.Children[0]);var input=Assert.Single(panel.Children.OfType<TextBox>());
            Assert.Equal(original,input.Text);
            input.Text=next;panel.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Equal(next,editor.SelectedName);Assert.Equal(1,updates);
            Assert.Equal(originalPath.Replace(original,next,StringComparison.Ordinal),text.Text);
            Assert.Equal(Visibility.Collapsed,panel.Visibility);
            editor.SelectFormat(format==RemoteBaseFormat.Dump?RemoteBaseFormat.File:RemoteBaseFormat.Dump);
            Assert.Null(editor.SelectedName);
        });
    }

    [Fact]
    public void InvalidNameDoesNotChangeThePath()
    {
        Sta.Run(()=>
        {
            var text=new TextBlock();var editor=new BaseNameEditor(text,null);
            const string path="/srv/v8-ci/inputs/project/base/base.dt";
            editor.SetPath(path,RemoteBaseFormat.Dump);
            text.Inlines.OfType<Hyperlink>().Single().RaiseEvent(new RoutedEventArgs(Hyperlink.ClickEvent));
            var panel=Assert.IsType<StackPanel>(editor.Children[0]);
            panel.Children.OfType<TextBox>().Single().Text="../escape.dt";
            panel.Children.OfType<Button>().Single().RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Assert.Null(editor.SelectedName);Assert.Equal(path,text.Text);Assert.Equal(Visibility.Visible,panel.Visibility);
        });
    }
}
