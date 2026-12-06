using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using Microsoft.Win32;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed class OfflineServerSettings:StackPanel
{
    internal const string DirectoryLabel="Каталог файлов для образа на текущем ПК";
    internal CheckBox Mode {get;}=new(){Content="Сервер без интернета",Margin=new Thickness(0,10,0,8)};
    internal CheckBox DoNotStoreDistributions {get;}=new(){Content="Не хранить дистрибутивы 1С на сервере",Margin=new Thickness(0,10,0,8)};
    internal CheckBox DoNotStoreSystemDistributions {get;}=new()
    {
        Content="Не хранить системные дистрибутивы для образа на сервере",
        Margin=new Thickness(16,10,0,8),
        ToolTip="После подтверждённой сборки или доставки образа, а также при подключении, удаляет свободные наборы Astra Linux, системных пакетов и шрифтов из /srv/v8-ci/inputs/software/system/, которыми управляет v8-ci. Готовые Docker-образы и файлы на ПК сохраняются."
    };
    internal StackPanel DirectoryRow {get;}=new();
    private readonly TextBox directory=new(){Margin=new Thickness(0,2,0,8)};

    internal OfflineServerSettings(ServerProfile profile)
    {
        Mode.IsChecked=profile.ServerWithoutInternet;
        DoNotStoreDistributions.IsChecked=profile.DoNotStoreDistributions;
        DoNotStoreDistributions.ToolTip="Для всех проектов этого сервера: после подтверждённой сборки или доставки образа, а также при подключении, удаляет свободные серверные копии платформы 1С, EDT и v8-runner. Активная операция откладывает очистку. При следующей сборке файлы может понадобиться выбрать заново.";
        DoNotStoreSystemDistributions.IsChecked=profile.DoNotStoreSystemDistributions;
        ToolTipService.SetShowOnDisabled(DoNotStoreSystemDistributions,true);
        directory.Text=profile.ImageFilesDirectory;
        AutomationProperties.SetName(directory,DirectoryLabel);
        Children.Add(DoNotStoreDistributions);
        var offlineOptions=new WrapPanel();
        offlineOptions.Children.Add(Mode);
        offlineOptions.Children.Add(DoNotStoreSystemDistributions);
        Children.Add(offlineOptions);
        DirectoryRow.Children.Add(new TextBlock{Text=DirectoryLabel});
        var row=new DockPanel();
        var browse=new Button{Content="Обзор…",Margin=new Thickness(8,0,0,8)};
        browse.Click+=(_,_)=>
        {
            var dialog=new OpenFolderDialog{Title=DirectoryLabel};
            if(System.IO.Directory.Exists(directory.Text))dialog.InitialDirectory=directory.Text;
            if(dialog.ShowDialog()==true)directory.Text=dialog.FolderName;
        };
        var copy=new Button{Content="⧉",Margin=new Thickness(8,0,0,8),ToolTip="Копировать путь"};
        AutomationProperties.SetName(copy,"Копировать каталог файлов для образа на текущем ПК");
        copy.Click+=(_,_)=>{if(directory.Text.Length>0)Clipboard.SetText(directory.Text);};
        DockPanel.SetDock(browse,Dock.Right);DockPanel.SetDock(copy,Dock.Right);
        row.Children.Add(browse);row.Children.Add(copy);row.Children.Add(directory);
        DirectoryRow.Children.Add(row);Children.Add(DirectoryRow);
        void Update()=>DirectoryRow.IsEnabled=DoNotStoreSystemDistributions.IsEnabled=Mode.IsChecked==true;
        Mode.Checked+=(_,_)=>Update();Mode.Unchecked+=(_,_)=>Update();Update();
    }

    internal ServerProfile Apply(ServerProfile profile)=>profile with
    {
        ServerWithoutInternet=Mode.IsChecked==true,
        DoNotStoreDistributions=DoNotStoreDistributions.IsChecked==true,
        DoNotStoreSystemDistributions=Mode.IsChecked==true&&DoNotStoreSystemDistributions.IsChecked==true,
        ImageFilesDirectory=directory.Text.Trim()
    };
}
