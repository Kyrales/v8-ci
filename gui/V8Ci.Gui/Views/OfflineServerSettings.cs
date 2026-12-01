using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed class OfflineServerSettings:StackPanel
{
    internal CheckBox Mode {get;}=new(){Content="Сервер без интернета",Margin=new Thickness(0,10,0,8)};
    internal StackPanel DirectoryRow {get;}=new();
    private readonly TextBox directory=new(){Margin=new Thickness(0,2,0,8)};

    internal OfflineServerSettings(ServerProfile profile)
    {
        Mode.IsChecked=profile.ServerWithoutInternet;
        directory.Text=profile.ImageFilesDirectory;
        AutomationProperties.SetName(directory,"Каталог файлов для образа");
        Children.Add(Mode);
        DirectoryRow.Children.Add(new TextBlock{Text="Каталог файлов для образа"});
        var row=new DockPanel();
        var browse=new Button{Content="Обзор…",Margin=new Thickness(8,0,0,8)};
        browse.Click+=(_,_)=>
        {
            var dialog=new OpenFolderDialog{Title="Каталог файлов для образа"};
            if(System.IO.Directory.Exists(directory.Text))dialog.InitialDirectory=directory.Text;
            if(dialog.ShowDialog()==true)directory.Text=dialog.FolderName;
        };
        var copy=new Button{Content="⧉",Margin=new Thickness(8,0,0,8),ToolTip="Копировать путь"};
        AutomationProperties.SetName(copy,"Копировать каталог файлов для образа");
        copy.Click+=(_,_)=>{if(directory.Text.Length>0)Clipboard.SetText(directory.Text);};
        DockPanel.SetDock(browse,Dock.Right);DockPanel.SetDock(copy,Dock.Right);
        row.Children.Add(browse);row.Children.Add(copy);row.Children.Add(directory);
        DirectoryRow.Children.Add(row);Children.Add(DirectoryRow);
        void Update()=>DirectoryRow.IsEnabled=Mode.IsChecked==true;
        Mode.Checked+=(_,_)=>Update();Mode.Unchecked+=(_,_)=>Update();Update();
    }

    internal ServerProfile Apply(ServerProfile profile)=>profile with
    {ServerWithoutInternet=Mode.IsChecked==true,ImageFilesDirectory=directory.Text.Trim()};
}
