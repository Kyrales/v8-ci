using System.Windows;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

public partial class DirectRunsView
{
    private IReadOnlyList<DirectRunSubmission> historyRows=[];
    private void FilterHistory(object sender,RoutedEventArgs e)
    {
        if(HistorySearch is null || HistoryStatus is null || History is null) return;
        ApplyHistoryFilter();
    }
    private void ApplyHistoryFilter()
    {
        var search=HistorySearch.Text.Trim();
        var status=HistoryStatus.SelectedItem as string ?? "Все";
        var rows=historyRows.Where(row=>(status=="Все" || row.StatusLabel==status) &&
            (search.Length==0 || new[]{row.RunIdLabel,row.Id,row.Pipeline,row.Profile,row.BranchDisplay,row.Commit,row.ImageLabel}
                .Any(value=>value?.Contains(search,StringComparison.OrdinalIgnoreCase)==true))).ToArray();
        var previous=replacingRows;
        replacingRows=true;
        try
        {
            History.ItemsSource=rows;
            selected=rows.FirstOrDefault(row=>row.Id==selected?.Id)??rows.FirstOrDefault();
            History.SelectedItem=selected;
            HistoryDetails.Visibility=selected is null?Visibility.Collapsed:Visibility.Visible;
            OpenHistoryResult.IsEnabled=selected is not null;
        }
        finally { replacingRows=previous; }
    }
    private void CopyHistoryId(object sender,RoutedEventArgs e)
    {
        if(History.SelectedItem is DirectRunSubmission row) Clipboard.SetText(row.RunIdLabel);
    }
    private void CopyDetail(object sender,RoutedEventArgs e)
    {
        if(sender is Button {Tag:string value} && value.Length>0 && value is not ("Не зафиксирован" or "Не определён")) Clipboard.SetText(value);
    }
}
