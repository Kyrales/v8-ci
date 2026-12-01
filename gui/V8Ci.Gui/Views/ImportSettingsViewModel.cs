using System.ComponentModel;
using System.Runtime.CompilerServices;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Views;

public sealed class ImportSettingsViewModel(ShellViewModel shell):INotifyPropertyChanged
{
    private string source="";
    private bool busy;
    public string TargetRepository=>shell.RepositoryPath;
    public string SourceRepository{get=>source;set{source=value;Changed();Changed(nameof(CanCopy));}}
    public bool IsBusy=>busy;
    public bool CanEdit=>!busy;
    public bool CanCopy=>!busy&&!string.IsNullOrWhiteSpace(source);
    public string? Status{get;private set;}
    public async Task<bool> CopyAsync(CancellationToken ct)
    {
        if(!CanCopy)return false;
        busy=true;Status="Копирование настроек…";Notify();
        try
        {
            var result=await shell.CopyProjectSettingsAsync(SourceRepository,ct);
            Status=result.Success?"Настройки скопированы и сохранены. Отчёт: "+result.ReportPath:shell.Error??"Не удалось завершить копирование.";
            return result.Success;
        }
        finally{busy=false;Notify();}
    }
    private void Notify(){Changed(nameof(IsBusy));Changed(nameof(CanEdit));Changed(nameof(CanCopy));Changed(nameof(Status));}
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName]string? name=null)=>PropertyChanged?.Invoke(this,new(name));
}
