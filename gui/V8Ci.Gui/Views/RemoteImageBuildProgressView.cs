using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Diagnostics;
using System.Windows.Threading;
using V8Ci.Gui.Servers;

namespace V8Ci.Gui.Views;

internal sealed class RemoteImageBuildProgressView : StackPanel
{
    private readonly TextBlock heading=new(){FontSize=18,FontWeight=FontWeights.SemiBold,Margin=new(0,0,0,12)};
    private readonly TextBlock detail=new(){TextWrapping=TextWrapping.Wrap,Margin=new(0,8,0,12)};
    private readonly ProgressBar bar=new(){Height=20,Minimum=0,Maximum=100,IsIndeterminate=true};
    private readonly TextBlock percentage=new(){HorizontalAlignment=HorizontalAlignment.Center,VerticalAlignment=VerticalAlignment.Center,FontWeight=FontWeights.SemiBold,Visibility=Visibility.Collapsed,IsHitTestVisible=false};
    private readonly TextBlock timing=new(){Margin=new(12,0,0,0),VerticalAlignment=VerticalAlignment.Top};
    private readonly DispatcherTimer elapsedTimer=new(){Interval=TimeSpan.FromSeconds(1)};
    private readonly Stopwatch elapsedClock=Stopwatch.StartNew();
    private TimeSpan elapsedBase;
    private readonly TextBlock[] stages;
    private readonly string[] names;
    private readonly bool offline;
    private readonly bool local;
    private bool localUpdateStarted;
    internal RemoteImageBuildProgressView(string reference,bool offline=false,bool requiresPush=true,bool local=false,bool transfer=false)
    {
        this.offline=offline;
        this.local=local;
        names=local?["Проверка файлов на ПК","Подготовка контекста и v8-runner","Сборка Docker-образа","Проверка и применение"]:offline?["Проверка файлов на ПК","Актуализация файлов на ПК","Проверка файлов на сервере","Передача изменённых файлов","Подготовка системного образа","Сборка без интернета","Проверка"]:
            ["Передача файлов","Проверка файлов и v8-runner","Сборка Docker-образа",requiresPush?"Проверка и публикация":"Проверка"];
        if(offline&&requiresPush)names=[..names,"Публикация"];
        if(local&&transfer)names=[..names,"Передача на сервер"];
        AutomationProperties.SetName(bar,"Выполнение сборки CI-образа");
        Children.Add(heading);
        var identity=new DockPanel{Margin=new(0,0,0,12)};
        DockPanel.SetDock(timing,Dock.Right);identity.Children.Add(timing);
        identity.Children.Add(new TextBlock{Text=reference,TextWrapping=TextWrapping.Wrap});
        Children.Add(identity);
        var meter=new Grid();meter.Children.Add(bar);meter.Children.Add(percentage);
        percentage.SetResourceReference(TextBlock.ForegroundProperty,"BackgroundBrush");
        Children.Add(meter);Children.Add(detail);
        stages=names.Select(name=>new TextBlock{Text=name,Margin=new(0,6,0,6)}).ToArray();
        foreach(var stage in stages) Children.Add(stage);
        Update(local?"validate":"transfer",local?"":"Подготовка передачи файлов");
        elapsedTimer.Tick+=(_,_)=>RenderElapsed();
        Loaded+=(_,_)=>{if(elapsedClock.IsRunning)elapsedTimer.Start();};
        Unloaded+=(_,_)=>elapsedTimer.Stop();
        RenderElapsed();
    }
    internal void Elapsed(TimeSpan? duration,bool finished)
    {
        timing.Visibility=duration is null?Visibility.Collapsed:Visibility.Visible;
        if(duration is not {} value){elapsedTimer.Stop();return;}
        elapsedBase=value;elapsedClock.Restart();
        if(finished){elapsedClock.Stop();elapsedTimer.Stop();}
        else if(IsLoaded)elapsedTimer.Start();
        RenderElapsed();
    }
    private void RenderElapsed()
    {
        var value=elapsedBase+elapsedClock.Elapsed;
        timing.Text=$"{(elapsedClock.IsRunning?"Прошло":"Всего")}: {(long)value.TotalHours:00}:{value.Minutes:00}:{value.Seconds:00}";
    }
    private void ShowPercentage()
    {
        percentage.Text=$"{bar.Value:N0}%";percentage.Visibility=Visibility.Visible;
    }
    internal void Preparation(OfflinePreparationProgress value)
    {
        localUpdateStarted|=value.State is "Загружается" or "Подготавливается" or "Скачивание" or "Подготовка архива";
        var stage=localUpdateStarted?"prepare-update":"prepare-check";
        Update(stage,$"{value.Component} · {value.File} · {value.State}");
        if(value.State=="Загружается"&&value.Total>0)
        {bar.IsIndeterminate=false;bar.Value=Math.Min(100,100.0*value.Bytes/value.Total);ShowPercentage();detail.Text+=$" · {value.Bytes/1048576.0:N1} из {value.Total/1048576.0:N1} МБ";}
    }
    internal void Message(string value)
    {
        if(value.StartsWith("Уже на сервере",StringComparison.Ordinal)||value=="Проверка файлов на сервере")Update("server-check",value);
        else Update("transfer",value);
    }
    internal void Transfer(RemoteImageTransferProgress value)
    {
        Update("transfer","Передача: "+value.FileName);
        bar.IsIndeterminate=value.TotalBytes<=0;
        bar.Value=value.TotalBytes>0?Math.Min(value.Completed?100:99,100.0*value.BytesRead/value.TotalBytes):0;
        if(!bar.IsIndeterminate)ShowPercentage();
        detail.Text=value.TotalBytes>0?$"{value.FileName} · {value.BytesRead/1048576.0:N1} из {value.TotalBytes/1048576.0:N1} МБ":$"{value.FileName} · {value.BytesRead/1048576.0:N1} МБ";
    }
    internal void Update(string stage,string message,string status="running",bool verified=false)
    {
        var index=local?stage switch {"validate"=>0,"prepare"=>1,"build"=>2,"verify" or "apply"=>3,"transfer"=>names.Length-1,"complete"=>names.Length-1,_=>-1}:offline?stage switch {"prepare-check"=>0,"prepare-update"=>1,"server-check"=>2,"transfer" or "start" or "inputs" or "runner"=>3,
            "system" or "import"=>4,"image" or "overlay"=>5,"verify" or "sonar-scanner"=>6,"publish" or "save-inputs" or "complete" or "reused"=>names.Length-1,_=>-1}:
            stage switch {"prepare-check" or "prepare-update" or "server-check" or "transfer" or "start"=>0,"inputs" or "runner"=>1,"image" or "overlay"=>2,"verify" or "sonar-scanner" or "publish" or "save-inputs" or "complete" or "reused"=>3,_=>-1};
        var failed=status=="failed";
        var unverified=status is "succeeded" or "ready" && !verified;
        heading.Text=verified?"CI-образ готов":failed?"Ошибка сборки":status=="unknown"?"Результат операции требует проверки":unverified?"Сборка завершена · проверка образа не подтверждена":local?"Подготовка CI-образа":"Сборка на сервере";
        detail.Text=message;
        detail.Visibility=string.IsNullOrWhiteSpace(message)||names.Contains(message,StringComparer.Ordinal)?Visibility.Collapsed:Visibility.Visible;
        bar.IsIndeterminate=!verified && !failed && !unverified && status!="unknown";
        bar.Value=verified?100:0;
        percentage.Visibility=Visibility.Collapsed;
        if(verified)ShowPercentage();
        bar.SetResourceReference(Control.ForegroundProperty,failed?"ErrorBrush":"AccentBrush");
        for(var i=0;i<stages.Length;i++)
        {
            stages[i].Text=(verified || i<index?"✓ ":i==index?failed?"! ":"▶ ":"○ ")+names[i];
            stages[i].SetResourceReference(TextBlock.ForegroundProperty,verified || i<index?"SuccessBrush":i==index?failed?"ErrorBrush":"TextBrush":"MutedBrush");
        }
    }
    internal void LocalProgress(V8Ci.Gui.Docker.LocalBuildProgress value)
    {
        Update(value.Stage,value.Message);
        if(value.TotalBytes is >0 && value.Bytes is {} bytes)
        {bar.IsIndeterminate=false;bar.Value=Math.Clamp(100d*bytes/value.TotalBytes.Value,0,100);ShowPercentage();}
    }
    internal void LocalResult(V8Ci.Gui.Docker.LocalBuildProgress value,V8Ci.Gui.Docker.LocalImageBuildResult result,
        bool? successful=null,string? message=null,bool unknown=false)
    {
        var success=successful??(result.Verified && result.Application?.Applied==true && !result.Uncertain);
        Update(success?"complete":value.Stage,message??result.Error??result.Application?.Message??"",
            success?"succeeded":result.Uncertain||unknown?"unknown":"failed",success);
    }
}
