using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Shell;

namespace V8Ci.Gui.Views;

public abstract class ImportEditableRow : INotifyPropertyChanged
{
    public event PropertyChangedEventHandler? PropertyChanged;
    protected void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}

public sealed class ImportMappingRow : ImportEditableRow
{
    private string source = "", target = "";
    public string Source { get => source; set { source = value; Changed(); } }
    public string Target { get => target; set { target = value; Changed(); } }
    private bool keep;
    public bool Keep { get => keep; set { keep = value; Changed(); } }
}

public sealed class ImportReviewRow(ImportDocumentReview document) : ImportEditableRow
{
    public ImportDocumentReview Document { get; } = document;
    public string SourcePath => Document.SourcePath;
    public string? TargetPath => Document.TargetPath;
    public string Status => Document.Status;
    public bool CanChooseFormat => Document.CanChooseFormat;
    public bool CanReview => Status.Contains("Неизвестные поля", StringComparison.Ordinal) ||
        Status.Contains("Поля требуют проверки", StringComparison.Ordinal) || Status == "Проверен вручную";
    private bool reviewed;
    public bool Reviewed { get => reviewed; set { reviewed = value; Changed(); } }
    private string? format;
    public string? Format { get => format; set { format = value; Changed(); } }
    private string baseDirectory = "";
    public string BaseDirectory { get => baseDirectory; set { baseDirectory = value; Changed(); } }
}

public sealed class ImportResourceRow(string label, string? name) : ImportEditableRow
{
    public string Label { get; } = label;
    public string Name { get; } = name ?? "Нужно заполнить";
    private bool shared;
    public bool Shared { get => shared; set { shared = value; Changed(); } }
}

public sealed class ImportSettingsViewModel(ShellViewModel shell) : INotifyPropertyChanged
{
    private long revision, preparedRevision;
    private bool busy;
    private ImportDraft? draft;
    private string source = "", configuration = "";
    private string? error;
    private readonly Dictionary<string, string> reviewedHashes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> formats = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, string> vaRoots = new(StringComparer.OrdinalIgnoreCase);
    public string TargetRepository => shell.RepositoryPath;
    public string SourceRepository { get => source; set { source = value; ClearSelections(); Invalidate(); Changed(); } }
    public string SourceConfiguration { get => configuration; set { configuration = value; ClearSelections(); Invalidate(); Changed(); } }
    public ObservableCollection<ImportMappingRow> Mappings { get; } = [];
    public ObservableCollection<ImportReviewRow> Reviews { get; } = [];
    public ObservableCollection<ImportResourceRow> ResourceChoices { get; } = [];
    public IReadOnlyList<string> Unresolved => draft?.UnresolvedPaths ?? [];
    public IReadOnlyList<string> Resources => draft?.ResourceCollisions ?? [];
    public IReadOnlyList<string> RequiredVariables => draft?.RequiredVariables ?? [];
    public IReadOnlyList<string> Excluded => draft?.ExcludedFiles ?? [];
    public bool IsBusy => busy;
    public bool CanPrepare => !busy;
    public bool CanApply => !busy && draft is not null && revision == preparedRevision;
    public string? Error { get => error; private set { error = value; Changed(); } }
    public string Summary => draft is null ? "" : $"Файлов: {draft.CopiedFiles.Count} · Требуют проверки: {draft.UnresolvedPaths.Count}";
    private void Invalidate() { revision++; Changed(nameof(CanApply)); }
    private void ClearSelections() { reviewedHashes.Clear(); formats.Clear(); vaRoots.Clear(); Reviews.Clear(); ResourceChoices.Clear(); }
    public void AddMapping()
    {
        var row = new ImportMappingRow(); row.PropertyChanged += (_, _) => Invalidate();
        Mappings.Add(row); Invalidate();
    }
    public void RemoveMapping(ImportMappingRow row) { Mappings.Remove(row); Invalidate(); }
    public async Task<bool> PrepareAsync(CancellationToken ct)
    {
        if (busy) return false;
        SetBusy(true); Error = null; draft = null;
        var inputRevision = revision;
        try
        {
            foreach (var row in Reviews)
            {
                if (row.Reviewed) reviewedHashes[row.SourcePath] = row.Document.ContentHash;
                else if (row.CanReview) reviewedHashes.Remove(row.SourcePath);
                if (row.Format is "vanessa" or "vanessa-runner") formats[row.SourcePath] = row.Format;
                if (!string.IsNullOrWhiteSpace(row.BaseDirectory)) vaRoots[row.SourcePath] = row.BaseDirectory;
                else vaRoots.Remove(row.SourcePath);
            }
            var options = new ImportOptions
            {
                SourceConfigurationPath = string.IsNullOrWhiteSpace(SourceConfiguration) ? null : SourceConfiguration,
                DirectoryMappings = Mappings.Where(row => !row.Keep && !string.IsNullOrWhiteSpace(row.Source)).ToDictionary(row => row.Source, row => row.Target, StringComparer.OrdinalIgnoreCase),
                KeepExternalPaths = Mappings.Where(row => row.Keep && !string.IsNullOrWhiteSpace(row.Source)).Select(row => row.Source).ToHashSet(StringComparer.OrdinalIgnoreCase),
                ReviewedDocumentHashes = new Dictionary<string, string>(reviewedHashes, StringComparer.OrdinalIgnoreCase),
                TestSettingsFormats = new Dictionary<string, string>(formats, StringComparer.OrdinalIgnoreCase),
                VaPathRoots = new Dictionary<string, string>(vaRoots, StringComparer.OrdinalIgnoreCase)
            };
            var prepared = await shell.PrepareImportAsync(SourceRepository, options, ct);
            if (prepared is null) { Error = shell.Error ?? "Подготовка отменена."; return false; }
            Reviews.Clear(); ResourceChoices.Clear();
            foreach (var review in prepared.DocumentReviews)
            {
                var row = new ImportReviewRow(review) { Reviewed = reviewedHashes.TryGetValue(review.SourcePath, out var hash) && hash == review.ContentHash,
                    BaseDirectory = vaRoots.GetValueOrDefault(review.SourcePath) ?? "", Format = formats.GetValueOrDefault(review.SourcePath) ?? review.Format };
                row.PropertyChanged += (_, _) => Invalidate(); Reviews.Add(row);
            }
            foreach (var issue in prepared.Documents.ImportGuard!.Restrictions.Where(issue => issue.Kind == "resource"))
                ResourceChoices.Add(new(issue.Label, prepared.Documents.ImportGuard.ResourceName(issue.Label)));
            draft = prepared; preparedRevision = inputRevision;
            return true;
        }
        catch (ArgumentException) { Error = "Проверьте пути и повторяющиеся сопоставления каталогов."; return false; }
        finally
        {
            SetBusy(false); Changed(nameof(Summary)); Changed(nameof(Unresolved)); Changed(nameof(Resources));
            Changed(nameof(RequiredVariables)); Changed(nameof(Excluded));
        }
    }
    public async Task<bool> ApplyAsync(CancellationToken ct)
    {
        if (!CanApply) return false;
        SetBusy(true);
        try
        {
            draft!.Documents.ImportGuard!.SetSharedResources(ResourceChoices.Where(choice => choice.Shared).Select(choice => choice.Label));
            var applied = await shell.ApplyImportAsync(draft!, ct);
            if (!applied) Error = shell.Error;
            else draft = null;
            return applied;
        }
        catch (InvalidOperationException) { Error = "Заполните имя ресурса перед подтверждением совместного использования."; return false; }
        finally { SetBusy(false); }
    }
    private void SetBusy(bool value) { busy = value; Changed(nameof(IsBusy)); Changed(nameof(CanApply)); Changed(nameof(CanPrepare)); }
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
