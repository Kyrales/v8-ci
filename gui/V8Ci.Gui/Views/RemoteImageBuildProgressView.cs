using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed class RemoteImageBuildProgressView : StackPanel
{
    private readonly TextBlock heading=new(){FontSize=18,FontWeight=FontWeights.SemiBold,Margin=new(0,0,0,12)};
    private readonly TextBlock detail=new(){TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,12)};
    private readonly ProgressBar bar=new(){Height=12,Minimum=0,Maximum=100,IsIndeterminate=true};
    private readonly TextBlock[] stages;
    private static readonly string[] Names=["Передача файлов","Проверка входов и загрузка v8-runner","Сборка Docker-образа","Проверка и публикация"];
    internal RemoteImageBuildProgressView(string reference)
    {
        AutomationProperties.SetName(bar,"Выполнение сборки CI-образа");
        Children.Add(heading);
        Children.Add(new TextBlock{Text=reference,TextWrapping=TextWrapping.Wrap,Margin=new(0,0,0,12)});
        Children.Add(bar);Children.Add(detail);
        stages=Names.Select(name=>new TextBlock{Text=name,Margin=new(0,6,0,6)}).ToArray();
        foreach(var stage in stages) Children.Add(stage);
        Update("transfer","Подготовка передачи файлов");
    }
    internal void Transfer(RemoteImageTransferProgress value)
    {
        Update("transfer","Передача: "+value.FileName);
        bar.IsIndeterminate=false;
        bar.Value=value.TotalBytes>0?Math.Min(value.Completed?100:99,100.0*value.BytesRead/value.TotalBytes):0;
        detail.Text=$"{value.FileName} · {value.BytesRead/1048576.0:N1} из {value.TotalBytes/1048576.0:N1} МБ · {bar.Value:N0}%";
    }
    internal void Update(string stage,string message,string status="running",bool verified=false)
    {
        var index=stage switch {"transfer" or "start"=>0,"inputs" or "runner"=>1,"image" or "overlay"=>2,"verify" or "publish" or "save-inputs" or "complete"=>3,_=>-1};
        var failed=status=="failed";
        var unverified=status is "succeeded" or "ready" && !verified;
        heading.Text=verified?"CI-образ готов":failed?"Ошибка сборки":unverified?"Сборка завершена · проверка образа не подтверждена":"Сборка на сервере";
        detail.Text=message;
        bar.IsIndeterminate=!verified && !failed && !unverified;
        bar.Value=verified?100:0;
        bar.SetResourceReference(Control.ForegroundProperty,failed?"ErrorBrush":"AccentBrush");
        for(var i=0;i<stages.Length;i++)
        {
            stages[i].Text=(verified || i<index?"✓ ":i==index?failed?"! ":"▶ ":"○ ")+Names[i];
            stages[i].SetResourceReference(TextBlock.ForegroundProperty,verified || i<index?"SuccessBrush":i==index?failed?"ErrorBrush":"TextBrush":"MutedBrush");
        }
    }
}
