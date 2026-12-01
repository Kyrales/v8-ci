using System.Windows;
using Microsoft.Win32;

namespace V8Ci.Gui.Views;

public partial class ImportSettingsView:Window
{
    public ImportSettingsViewModel Model{get;}
    public ImportSettingsView(ImportSettingsViewModel model)
    {Model=model;InitializeComponent();DataContext=model;Closing+=(_,args)=>args.Cancel=Model.IsBusy;}
    private void ChooseSource(object sender,RoutedEventArgs e)
    {
        if(Model.IsBusy)return;
        var picker=new OpenFolderDialog{Title="Проект-источник"};
        if(picker.ShowDialog(this)==true)Model.SourceRepository=picker.FolderName;
    }
    private async void Copy(object sender,RoutedEventArgs e)
    {
        if(await Model.CopyAsync(CancellationToken.None))
        {
            // Keep the result/report path visible without adding a separate apply step.
            CopyButton.IsEnabled=false;
        }
    }
}
