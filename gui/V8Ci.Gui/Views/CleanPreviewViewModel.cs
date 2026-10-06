using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using V8Ci.Gui.Execution;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed class CleanPreviewViewModel(CleanService service,
    Func<CleanRequest, CancellationToken, Task<OperationSnapshot>> snapshotFactory,
    IReadOnlyList<CleanRoot> roots) : INotifyPropertyChanged, IDisposable
{
    private int days = 30;
    private CleanRoot? selectedRoot;
    public IReadOnlyList<CleanRoot> Roots { get; } = roots;
    public int RetentionDays { get => days; set { if (busy || value == days) return; days = value; Invalidate(); Changed(); } }
    public CleanRoot? SelectedRoot { get => selectedRoot; set { if (busy || value == selectedRoot) return; selectedRoot = value; Invalidate(); Changed(); } }
    private bool busy;
    public bool IsBusy => busy;
    public bool InputsEditable => !busy;
    public bool CanPreview => !busy && days is > 0 and <= 36500;
    public bool CanDelete => CanPreview && service.CanDelete;
    public CleanPreview? Report => service.Report;
    public string Summary => Report is not { } report ? "" : report.DryRun ?
        $"К удалению: {report.Actions.Count} · байт: {report.Counters.CandidateSizeBytes?.ToString() ?? "неизвестно"} · пропущено: {report.Counters.Skipped} · ошибок: {report.Counters.Failed}" :
        $"Удалено: {report.Counters.Deleted} · байт: {report.Counters.DeletedSizeBytes?.ToString() ?? "неизвестно"} · пропущено: {report.Counters.Skipped} · ошибок: {report.Counters.Failed}";
    public string Status { get; private set; } = "";
    public string? Error { get; private set; }
    public ObservableCollection<string> Log { get; } = [];
    public async Task PreviewAsync(CancellationToken ct) => await ExecuteAsync(true, ct);
    public async Task DeleteAsync(CancellationToken ct)
    {
        if (!CanDelete) return;
        await ExecuteAsync(false, ct);
    }
    private void Invalidate() { service.Invalidate(); Changed(nameof(Report)); Changed(nameof(Summary)); Changed(nameof(CanPreview)); Changed(nameof(CanDelete)); }
    private async Task ExecuteAsync(bool preview, CancellationToken ct)
    {
        if (!CanPreview) return;
        busy = true; Error = null; Status = preview ? "Проверка истории" : "Очистка истории"; Refresh();
        void Capture(CliOutput line)
        {
            if (line.Stream != CliOutputStream.StandardError) return;
            Log.Add(line.Text); if (Log.Count > 500) Log.RemoveAt(0);
        }
        service.Output += Capture;
        try
        {
            var snapshot = await snapshotFactory(new(TimeSpan.FromDays(days), string.IsNullOrEmpty(selectedRoot?.RootId) ? null : selectedRoot.RootId, preview), ct);
            if (!snapshot.ConfigurationReady) throw new InvalidOperationException("Сохраните настройки и подтвердите политику хоста.");
            var compatibility = await new CliCompatibility().CheckAsync(snapshot, ct);
            if (!compatibility.CanRun) throw new IOException(string.Join("\n", compatibility.Diagnostics));
            var report = preview ? await service.PreviewAsync(snapshot, ct) : await service.DeleteAsync(snapshot, ct);
            Status = preview ? report.CanDelete ? "Предварительный просмотр готов" : "Обход не завершён" :
                report.Complete ? "Очистка завершена" : "Очистка завершена с ошибками";
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or ArgumentException or System.Text.Json.JsonException)
        { service.Invalidate(); Error = error is IOException or InvalidOperationException ? error.Message : "CLI вернул некорректный отчёт очистки. Проверьте журнал CLI."; Status = "Очистка не завершена"; }
        finally { service.Output -= Capture; busy = false; Refresh(); }
    }
    private void Refresh()
    {
        foreach (var name in new[] { nameof(IsBusy), nameof(InputsEditable), nameof(CanPreview), nameof(CanDelete), nameof(Report), nameof(Summary), nameof(Status), nameof(Error) }) Changed(name);
    }
    public void Dispose() => service.Dispose();
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
