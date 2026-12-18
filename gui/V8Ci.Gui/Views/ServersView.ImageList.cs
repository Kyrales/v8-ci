using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class ServersView
{
    private readonly Dictionary<string,string> imageSearch=[];
    private readonly HashSet<string> allProjectImages=[];
    private async Task CheckImageCompatibilityAsync(Func<Task> check)
    {
        StatusText.Text="Проверка совместимости образа…";
        var meter=new ProgressBar{IsIndeterminate=true,Height=6,Margin=new Thickness(0,0,0,10)};
        ContentPanel.Children.Insert(0,meter);
        try{await check();}
        finally{ContentPanel.Children.Remove(meter);StatusText.Text="";}
    }
    internal void RenderImageNavigation(Func<Task> back, params Button[] actions)
    {
        var toolbar=new DockPanel{Margin=new Thickness(0,0,0,12),LastChildFill=false};
        var previous=Button("← Назад",back);previous.HorizontalAlignment=HorizontalAlignment.Left;
        DockPanel.SetDock(previous,Dock.Left);toolbar.Children.Add(previous);
        var commands=new WrapPanel{HorizontalAlignment=HorizontalAlignment.Right};
        foreach(var action in actions){action.Margin=new Thickness(8,0,0,0);commands.Children.Add(action);}
        DockPanel.SetDock(commands,Dock.Right);toolbar.Children.Add(commands);
        ContentPanel.Children.Add(toolbar);
    }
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
    internal void RenderImageSearch(string target,IReadOnlyList<ServerImage> images,Func<ServerImage,Border> render,Func<ServerImage,bool>? primary=null,Func<ServerImage,bool>? project=null,
        bool hideProjectAliases=false)
    {
        var projectOnly=new CheckBox{Content="Только образы проекта",IsChecked=!allProjectImages.Contains(target),Margin=new Thickness(0,0,0,10)};
        if(project is not null)ContentPanel.Children.Add(projectOnly);
        ContentPanel.Children.Add(Text("Поиск образов"));
        var toolbar=new DockPanel{Margin=new Thickness(0,8,0,8)};
        var clear=new Button{Content="Сбросить",Margin=new Thickness(8,0,0,0)};DockPanel.SetDock(clear,Dock.Right);toolbar.Children.Add(clear);
        var query=new TextBox{Text=imageSearch.GetValueOrDefault(target)??"",ToolTip="Поиск по имени, тегу или ID образа"};
        AutomationProperties.SetName(query,"Поиск образов");toolbar.Children.Add(query);ContentPanel.Children.Add(toolbar);
        var list=new StackPanel();
        var viewport=new ScrollViewer{Content=list,VerticalScrollBarVisibility=ScrollBarVisibility.Visible,
            HorizontalScrollBarVisibility=ScrollBarVisibility.Disabled,Height=300,Padding=new Thickness(0,0,8,0),CanContentScroll=false};
        viewport.Resources.Add(typeof(System.Windows.Controls.Primitives.ScrollBar),FindResource("ImageListScrollBarStyle"));
        AutomationProperties.SetName(viewport,"Список образов");FillImageListViewport(viewport);ContentPanel.Children.Add(viewport);
        void Filter()
        {
            imageSearch[target]=query.Text;list.Children.Clear();viewport.ScrollToTop();
            IEnumerable<ServerImage> visible=images;
            if(project is not null&&projectOnly.IsChecked==true)
            {
                var ids=new HashSet<string>(StringComparer.Ordinal);
                visible=visible.Where(image=>primary is not null&&!primary(image)||
                    project(image)&&(!hideProjectAliases||string.IsNullOrEmpty(image.Id)||ids.Add(image.Id)));
            }
            var matches=visible.Where(image=>
                (image.Reference.Contains(query.Text.Trim(),StringComparison.OrdinalIgnoreCase)||image.Id.Contains(query.Text.Trim(),StringComparison.OrdinalIgnoreCase))).ToArray();
            if(matches.Length==0){list.Children.Add(Text(images.Count==0?"Нет образов.":project is not null&&projectOnly.IsChecked==true&&query.Text.Trim().Length==0?
                "Образы проекта не найдены. Снимите «Только образы проекта», чтобы выбрать другой образ.":"По запросу образы не найдены."));return;}
            var secondary=new StackPanel();
            foreach(var image in matches)
                if(primary is null||primary(image))list.Children.Add(render(image));else secondary.Children.Add(render(image));
            if(secondary.Children.Count>0)list.Children.Add(new Expander{Header="Служебные и прочие образы · "+secondary.Children.Count,Content=secondary,IsExpanded=query.Text.Trim().Length>0});
            if(project is not null&&projectOnly.IsChecked==true&&!matches.Any(project))list.Children.Insert(0,Text("Образы проекта не найдены. Снимите «Только образы проекта», чтобы выбрать другой образ."));
        }
        projectOnly.Checked+=(_,_)=>{allProjectImages.Remove(target);Filter();};
        projectOnly.Unchecked+=(_,_)=>{allProjectImages.Add(target);Filter();};
        query.TextChanged+=(_,_)=>Filter();clear.Click+=(_,_)=>query.Clear();Filter();
    }
}
