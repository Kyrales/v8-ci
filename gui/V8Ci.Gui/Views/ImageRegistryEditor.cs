using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed class ImageRegistryEditor : StackPanel
{
    private readonly Hyperlink link=new();
    private readonly Run prefix=new(),tail=new();
    private readonly ComboBox editor=new(){IsEditable=true};
    private readonly StackPanel editing=new(){Visibility=Visibility.Collapsed};
    private readonly TextBlock message=new(){TextWrapping=TextWrapping.Wrap};
    private readonly TextBlock publicationReason=new() { TextWrapping=TextWrapping.Wrap, Margin=new Thickness(10,8,0,0) };
    private bool publicationRequired;
    private readonly Func<string,Task> apply;
    internal readonly CheckBox Publication=new(){Content="Обновить на registry",Margin=new Thickness(0,8,0,0)};
    internal ImageRegistryEditor(string label,string registry,string suffix,Func<string,Task> apply)
    {
        this.apply=apply; Margin=new Thickness(0,8,0,12);
        Children.Add(new TextBlock {Text=label,FontWeight=FontWeights.SemiBold,Margin=new Thickness(0,0,0,6)});
        var text=new TextBlock {TextWrapping=TextWrapping.Wrap,FontFamily=new System.Windows.Media.FontFamily("Consolas")};
        link.Inlines.Add(prefix); link.ToolTip="Изменить registry";
        link.SetResourceReference(TextElement.ForegroundProperty,"AccentBrush");
        AutomationProperties.SetName(link,"Изменить registry образа");
        link.Click+=(_,_)=>{editor.Text=prefix.Text;editing.Visibility=Visibility.Visible;editor.Focus();};
        text.Inlines.Add(link);text.Inlines.Add(tail);Children.Add(text);
        AutomationProperties.SetName(editor,"Registry образа");
        var save=new Button {Content="Применить",HorizontalAlignment=HorizontalAlignment.Left,Margin=new Thickness(0,6,0,0)};
        save.Click+=async(_,_)=>await Save();
        editor.KeyDown+=async(_,e)=>{if(e.Key==Key.Enter){e.Handled=true;await Save();}else if(e.Key==Key.Escape){editing.Visibility=Visibility.Collapsed;message.Text="";}};
        editing.Children.Add(editor);editing.Children.Add(save);Children.Add(editing);Children.Add(message);
        var publicationRow=new DockPanel();
        DockPanel.SetDock(Publication,Dock.Left);
        publicationRow.Children.Add(Publication);
        publicationReason.SetResourceReference(TextBlock.ForegroundProperty,"MutedBrush");
        publicationRow.Children.Add(publicationReason);
        Children.Add(publicationRow);
        SetReference(registry,suffix);
        SetKnownRegistries([]);
    }
    internal void SetKnownRegistries(IReadOnlyList<string> hosts)
    {
        var previous=editor.Text;
        editor.ItemsSource=new[]{"local"}.Concat(hosts).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        editor.Text=previous;
    }
    internal void SetReference(string registry,string suffix,bool requirePublication=false)
    {
        if(prefix.Text!=registry||publicationRequired&&!requirePublication)Publication.IsChecked=false;
        prefix.Text=registry;tail.Text=suffix;
        publicationRequired=registry!="local"&&requirePublication;
        Publication.IsEnabled=registry!="local"&&!publicationRequired;
        if(publicationRequired)Publication.IsChecked=true;
        else if(registry=="local")Publication.IsChecked=false;
        publicationReason.Text="Тег используется в GitLab CI. Для его замены нужна публикация в registry.";
        publicationReason.Visibility=publicationRequired?Visibility.Visible:Visibility.Collapsed;
    }
    private async Task Save()
    {
        editing.IsEnabled=false;
        try {var value=ServerImageTarget.NormalizeRegistry(editor.Text);await apply(value);prefix.Text=value;editing.Visibility=Visibility.Collapsed;message.Text="";}
        catch(Exception error) when(error is ArgumentException or InvalidOperationException or System.IO.IOException or
            UnauthorizedAccessException or OperationCanceledException or TimeoutException or Renci.SshNet.Common.SshException or
            System.Net.Http.HttpRequestException or System.Text.Json.JsonException){message.Text=error is OperationCanceledException?"Изменение отменено.":error.Message;}
        finally {editing.IsEnabled=true;}
    }
}
