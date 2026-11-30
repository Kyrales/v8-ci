using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private readonly Dictionary<string,string> imageSearch=[];
    internal Border RenderImageRow(ServerImage image,bool current,string badgeText,params Button[] actions)
    {
        var row=(Border)Row(image.Reference,image.MetadataLabel+"\n"+image.Id,actions);
        if(!current)return row;
        AutomationProperties.SetName(row,"Текущий CI-образ");
        row.BorderThickness=new Thickness(4,1,1,1);row.CornerRadius=new CornerRadius(5);
        row.Padding=new Thickness(12,8,8,8);row.Margin=new Thickness(0,8,0,8);
        row.SetResourceReference(Border.BorderBrushProperty,"SuccessBrush");row.SetResourceReference(Border.BackgroundProperty,"RaisedBrush");
        var badge=Text(badgeText);badge.FontWeight=FontWeights.Bold;badge.Margin=new Thickness(0,0,0,6);
        badge.SetResourceReference(TextBlock.ForegroundProperty,"SuccessBrush");
        var panel=(DockPanel)row.Child;((StackPanel)panel.Children[panel.Children.Count-1]).Children.Insert(0,badge);
        return row;
    }
    internal void RenderImageSearch(string target,IReadOnlyList<ServerImage> images,Func<ServerImage,Border> render,Func<ServerImage,bool>? primary=null)
    {
        ContentPanel.Children.Add(Text("Поиск образов"));
        var toolbar=new DockPanel{Margin=new Thickness(0,8,0,8)};
        var clear=new Button{Content="Сбросить",Margin=new Thickness(8,0,0,0)};DockPanel.SetDock(clear,Dock.Right);toolbar.Children.Add(clear);
        var query=new TextBox{Text=imageSearch.GetValueOrDefault(target)??"",ToolTip="Поиск по имени, тегу или ID образа"};
        AutomationProperties.SetName(query,"Поиск образов");toolbar.Children.Add(query);ContentPanel.Children.Add(toolbar);
        var list=new StackPanel();ContentPanel.Children.Add(list);
        void Filter()
        {
            imageSearch[target]=query.Text;list.Children.Clear();
            var matches=images.Where(image=>image.Reference.Contains(query.Text.Trim(),StringComparison.OrdinalIgnoreCase)||image.Id.Contains(query.Text.Trim(),StringComparison.OrdinalIgnoreCase)).ToArray();
            if(matches.Length==0){list.Children.Add(Text(images.Count==0?"Нет образов.":"По запросу образы не найдены."));return;}
            var secondary=new StackPanel();
            foreach(var image in matches)
                if(primary is null||primary(image))list.Children.Add(render(image));else secondary.Children.Add(render(image));
            if(secondary.Children.Count>0)list.Children.Add(new Expander{Header="Служебные и прочие образы · "+secondary.Children.Count,Content=secondary,IsExpanded=query.Text.Trim().Length>0});
        }
        query.TextChanged+=(_,_)=>Filter();clear.Click+=(_,_)=>query.Clear();Filter();
    }
}
