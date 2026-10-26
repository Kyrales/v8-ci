using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Runtime.CompilerServices;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed class HistoryViewModel(ProjectIdentity project, Func<Task<HistoryIndex>> indexFactory, HistoryMappingStore? mappingStore = null) : INotifyPropertyChanged
{
    public ObservableCollection<ManagedHistoryBinding> ManagedBindings { get; } = [];
    public ObservableCollection<StoredHistoryMapping> UnavailableBindings { get; } = [];
    public StoredHistoryMapping? SelectedUnavailableBinding { get; set; }
    public bool HasUnavailableBindings => UnavailableBindings.Count != 0;
    public bool HasCiHistorySettings => ManagedRoots.Count != 0 || ManagedBindings.Count != 0 || UnavailableBindings.Count != 0;
    public IReadOnlyList<ManagedHistoryBinding> ManagedRoots { get; private set; } = [];
    public ManagedHistoryBinding? SelectedManagedRoot { get; set; }
    public ManagedHistoryBinding? SelectedManagedBinding { get; set; }
    public string CiProjectIdentity { get; set; } = "";
    private HistoryProjectMapping? mapping;
    public void SetManagedRoots(HistoryProjectMapping current, IReadOnlyList<ManagedHistoryBinding> roots)
    {
        mapping = current; ManagedRoots = roots; SelectedManagedRoot = roots.FirstOrDefault();
        Changed(nameof(ManagedRoots)); Changed(nameof(SelectedManagedRoot));
        try
        {
            ManagedBindings.Clear(); foreach (var binding in mappingStore?.GetBindings(current, roots) ?? []) ManagedBindings.Add(binding);
            UnavailableBindings.Clear(); foreach (var binding in mappingStore?.GetStored(current).Where(item => !roots.Any(root => root.RootId == item.RootId)) ?? []) UnavailableBindings.Add(binding);
            SelectedManagedBinding = null; SelectedUnavailableBinding = null;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Error = "Не удалось прочитать связи managed истории."; Changed(nameof(Error)); }
        Changed(nameof(HasCiHistorySettings));
        Changed(nameof(HasUnavailableBindings));
    }
    public async Task SaveManagedBindingAsync(bool remove, CancellationToken ct)
    {
        if (busy || mapping is null || mappingStore is null) return;
        try
        {
            var values = ManagedBindings.ToList();
            if (remove) { if (SelectedManagedBinding is not { } selected) return; values.Remove(selected); }
            else
            {
                if (SelectedManagedRoot is not { } root || !ManagedRoots.Contains(root) || !ManagedHistoryIdentity.ValidProject(CiProjectIdentity.Trim()))
                    throw new IOException("Выберите managed root и укажите CI project identity, например https://gitflic.ru/team/project.");
                var value = root with { CiProjectIdentity = CiProjectIdentity.Trim() }; if (!values.Contains(value)) values.Add(value);
            }
            mappingStore.Save(project, mapping.ConfigurationPath, values, ManagedRoots.Select(root => root.RootId).ToHashSet(StringComparer.Ordinal));
            ManagedBindings.Clear(); foreach (var value in values) ManagedBindings.Add(value);
            await RefreshAsync(ct);
        }
        catch (IOException error) { Error = error.Message; Changed(nameof(Error)); }
        catch (UnauthorizedAccessException) { Error = "Нет доступа к настройкам истории."; Changed(nameof(Error)); }
    }
    public async Task RemoveUnavailableBindingAsync(CancellationToken ct)
    {
        if (busy || mapping is null || mappingStore is null || SelectedUnavailableBinding is not { } selected || !UnavailableBindings.Contains(selected)) return;
        try
        {
            mappingStore.RemoveStored(mapping, selected);
            SetManagedRoots(mapping, ManagedRoots); await RefreshAsync(ct);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { Error = "Не удалось удалить недоступную связь истории."; Changed(nameof(Error)); }
    }
    public ObservableCollection<HistoryEntry> Entries { get; } = [];
    public IReadOnlyList<string> Statuses { get; } = ["Все", "Успешно", "Тесты не пройдены", "Ошибка", "Отменено", "В работе", "Неизвестно"];
    private string search = "", selectedStatus = "Все";
    private HistoryEntry? selected;
    private bool busy;
    public string Search { get => search; set { search = value.Length <= 256 ? value : value[..256]; Changed(); Changed(nameof(FilteredEntries)); } }
    public string SelectedStatus { get => selectedStatus; set { selectedStatus = value; Changed(); Changed(nameof(FilteredEntries)); } }
    public HistoryEntry? Selected { get => selected; set { selected = value; Changed(); Changed(nameof(HasSelection)); Changed(nameof(HasManagedSelection)); Changed(nameof(CanDeleteSelected)); } }
    public bool HasSelection => selected is not null;
    public bool HasManagedSelection => selected?.ManagedBinding is not null || selected?.Observation is { State: "terminal", IsStale: false, Cleanup.Retained: true };
    public bool CanDeleteSelected => !busy && selected is { Observation: { State: "terminal", IsStale: false, Cleanup: { Remaining: 0, Retained: false } } };
    public string? GetSelectedFolder()
    {
        if (selected is not { } entry || entry.Project != project || !Path.GetFileName(entry.RunRoot).Equals(entry.RunId.ToString(), StringComparison.OrdinalIgnoreCase)) return null;
        try { return Directory.Exists(entry.RunRoot) && ResultLinks.UnchangedPhysicalPath(entry.RunRoot) ? entry.RunRoot : null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException) { return null; }
    }
    public bool IsBusy => busy;
    public string? Error { get; private set; }
    public IEnumerable<HistoryEntry> FilteredEntries => Entries.Where(entry =>
        (selectedStatus == "Все" || entry.StatusLabel == selectedStatus) &&
        (search.Length == 0 || (entry.RunId + " " + entry.PipelineLabel + " " + entry.ProfileLabel).Contains(search, StringComparison.OrdinalIgnoreCase)));
    public async Task RefreshAsync(CancellationToken ct)
    {
        if (busy) return;
        busy = true; Changed(nameof(IsBusy)); Changed(nameof(CanDeleteSelected));
        try
        {
            var index = await indexFactory();
            var entries = await Task.Run(() => index.LoadAsync(project, ct), ct);
            var id = selected?.RunId; Entries.Clear(); foreach (var entry in entries) Entries.Add(entry);
            Selected = Entries.FirstOrDefault(entry => entry.RunId == id);
            Error = index.Diagnostics.Count == 0 ? null : string.Join("\n", index.Diagnostics);
            Changed(nameof(FilteredEntries)); Changed(nameof(Error));
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or InvalidOperationException or System.Text.Json.JsonException or System.Security.Cryptography.CryptographicException)
        { Error = "Не удалось прочитать историю. Проверьте настройки проекта и реестр операций."; Changed(nameof(Error)); }
        finally { busy = false; Changed(nameof(IsBusy)); Changed(nameof(CanDeleteSelected)); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
