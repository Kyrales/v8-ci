using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed class ManagedCleanupViewModel(ManagedCleanupInfo info, ManagedCleanupService service,
    Func<CleanupRequest, CancellationToken, Task<OperationSnapshot>> snapshotFactory) : INotifyPropertyChanged
{
    public ManagedCleanupInfo Info { get; } = info;
    public ObservableCollection<string> Log { get; } = [];
    public bool IsBusy { get; private set; }
    public bool CanStart => !IsBusy;
    public string Status { get; private set; } = "";
    public string? Error { get; private set; }
    public ObservedCleanup? Result { get; private set; }
    public string Summary => Result is { } result ? $"Удалено: {result.Removed} · осталось: {result.Remaining}" : "";
    public async Task ExecuteAsync(CancellationToken ct)
    {
        if (IsBusy) return;
        IsBusy = true; Error = null; Status = "Очистка managed ресурсов"; Refresh();
        void Capture(CliOutput line) { Log.Add(line.Text); if (Log.Count > 1000) Log.RemoveAt(0); }
        service.Output += Capture;
        try
        {
            var snapshot = await snapshotFactory(Info.Request, ct);
            var compatibility = await new CliCompatibility().CheckAsync(snapshot, ct);
            if (!compatibility.CanRun) throw new IOException(string.Join("\n", compatibility.Diagnostics));
            var code = await service.ExecuteAsync(snapshot, Info, ct);
            Status = code == 0 ? "Очистка завершена" : $"CLI завершён: код {code}";
            var observation = await new RunReader().ReadAsync(Info.RunRoot, CancellationToken.None);
            Result = observation.Cleanup;
            if (observation.IsStale) Error = "Состояние запуска не удалось перечитать. Проверьте журнал CLI.";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        { Error = "Очистка не завершена. Проверьте журнал CLI и состояние запуска."; Status = "Очистка не завершена"; }
        finally { service.Output -= Capture; IsBusy = false; Refresh(); }
    }
    public async Task CancelAsync()
    {
        try { await service.CancelAsync(); }
        catch (Exception error) when (error is IOException or InvalidOperationException)
        { Error = "Не удалось отменить команду. Проверьте журнал CLI."; Refresh(); }
    }
    private void Refresh() { foreach (var name in new[] { nameof(IsBusy), nameof(CanStart), nameof(Status), nameof(Error), nameof(Result), nameof(Summary) }) Changed(name); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
