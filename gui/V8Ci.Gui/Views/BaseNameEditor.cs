using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed class BaseNameEditor : StackPanel
{
    private readonly TextBlock path;
    private readonly TextBox input=new();
    private readonly TextBlock error=new(){TextWrapping=TextWrapping.Wrap};
    private readonly StackPanel editing=new(){Visibility=Visibility.Collapsed};
    private RemoteBaseFormat? format;
    private string currentName="";
    internal Action? Changed {get;set;}
    internal string? SelectedName {get;private set;}
    internal BaseNameEditor(TextBlock path,string? selectedName)
    {
        this.path=path;SelectedName=selectedName;
        var apply=new Button {Content="Применить",HorizontalAlignment=HorizontalAlignment.Left,Margin=new(0,6,0,0)};
        apply.Click+=(_,_)=>Apply();
        input.KeyDown+=(_,e)=>{if(e.Key==Key.Enter){e.Handled=true;Apply();}else if(e.Key==Key.Escape){e.Handled=true;editing.Visibility=Visibility.Collapsed;error.Text="";}};
        editing.Children.Add(input);editing.Children.Add(apply);editing.Children.Add(error);Children.Add(editing);
    }
    internal void SetPath(string value,RemoteBaseFormat sourceFormat)
    {
        if(format is not null && format!=sourceFormat)SelectedName=null;
        format=sourceFormat;
        path.Text=value;path.Inlines.Clear();
        var parts=value.Split('/');
        var readable=parts.Length>=7 && parts[3]=="inputs" && parts[5]=="base";
        currentName=SelectedName??(readable?parts[6]:sourceFormat==RemoteBaseFormat.Dump?"base.dt":"base");
        var label=sourceFormat==RemoteBaseFormat.Dump?"Изменить имя файла .dt на сервере":"Изменить имя папки файловой базы на сервере";
        AutomationProperties.SetName(input,label);
        var link=new Hyperlink(new Run(currentName)){ToolTip=label};
        link.SetResourceReference(TextElement.ForegroundProperty,"AccentBrush");
        AutomationProperties.SetName(link,label);
        link.Click+=(_,_)=>{input.Text=currentName;editing.Visibility=Visibility.Visible;input.Focus();input.SelectAll();};
        if(Children.Count>1)Children.RemoveAt(1);
        if(readable)
        {
            path.Inlines.Add(new Run(string.Join('/',parts.Take(6))+"/"));path.Inlines.Add(link);
            if(parts.Length>7)path.Inlines.Add(new Run("/"+string.Join('/',parts.Skip(7))));
        }
        else
        {
            path.Inlines.Add(new Run(value));
            var legacy=new TextBlock();legacy.Inlines.Add(new Run(sourceFormat==RemoteBaseFormat.Dump?"Имя файла: ":"Папка базы: "));legacy.Inlines.Add(link);Children.Add(legacy);
        }
    }
    internal void SelectFormat(RemoteBaseFormat value)
    {
        if(format is not null && format!=value){SelectedName=null;editing.Visibility=Visibility.Collapsed;error.Text="";}
        format=value;
    }
    private void Apply()
    {
        try
        {
            SelectedName=ServerImageBuild.ValidateBaseName(input.Text,format??RemoteBaseFormat.Dump);
            error.Text="";editing.Visibility=Visibility.Collapsed;Changed?.Invoke();
        }
        catch(ArgumentException exception){error.Text=exception.Message;}
    }
}
