using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;

namespace V8Ci.Gui.Tests;

public sealed class EditableComboBoxTests
{
    [Fact]
    public async Task EditableSelectorAllowsManualValueAndDropdownSelection()
    {
        await Sta.RunAsync(async()=>
        {
            var combo=new ComboBox {IsEditable=true,ItemsSource=new[]{"first","second"},Text="saved"};
            System.Windows.Automation.AutomationProperties.SetName(combo,"Образ");
            var window=new Window {Content=combo,Width=400,Height=100,ShowInTaskbar=false,Left=-20000,Top=-20000,WindowStartupLocation=WindowStartupLocation.Manual};
            window.Resources.MergedDictionaries.Add(new ResourceDictionary {Source=new Uri("/v8-ci_gui;component/Theme/Controls.xaml",UriKind.Relative)});
            try
            {
                window.Show(); await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                var edit=Assert.IsType<TextBox>(combo.Template.FindName("PART_EditableTextBox",combo));
                Assert.True(edit.IsVisible); Assert.Equal("saved",edit.Text);
                Assert.Equal("Образ",System.Windows.Automation.AutomationProperties.GetName(edit));
                edit.Text="manual/repository"; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal("manual/repository",combo.Text);
                combo.SelectedIndex=1; await Dispatcher.Yield(DispatcherPriority.ApplicationIdle);
                Assert.Equal("second",edit.Text);
            }
            finally {window.Close();}
        });
    }
}
