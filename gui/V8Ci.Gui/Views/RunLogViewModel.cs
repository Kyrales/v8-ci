using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.RegularExpressions;
using V8Ci.Gui.Projects;
using V8Ci.Gui.Runs;

namespace V8Ci.Gui.Views;

public sealed record LogStageChoice(string? Id, string Label);
public sealed record LogAttemptChoice(int? Number, string Label);
public sealed record AttemptTiming(int Number, DateTimeOffset StartedAt, DateTimeOffset? EndedAt);
public sealed record StageLogLine(DateTimeOffset? Timestamp, string StageId, string Source, int? Attempt, string Text)
{
    public string Caption => $"{Timestamp?.ToLocalTime().ToString("HH:mm:ss") ?? "—"} · {Source} · {Attempt?.ToString() ?? "—"}";
}

public sealed partial class RunLogViewModel : INotifyPropertyChanged
{
    private LogReader reader;
    private readonly string[] secrets;
    private readonly List<StageLogLine> lines = [];
    private readonly Dictionary<string, LogCursor> cursors = new(StringComparer.Ordinal);
    private RunObservation? observation;
    private string? selectedStage;
    private int? selectedAttempt;
    private string search = "", diagnostic = "";
    private bool reading, autoScroll = true, updatingChoices;
    private int nextSource;
    public ObservableCollection<LogStageChoice> Stages { get; } = [new(null, "Все этапы")];
    public ObservableCollection<LogAttemptChoice> Attempts { get; } = [new(null, "Все попытки")];
    public ObservableCollection<StageLogLine> VisibleLines { get; } = [];
    public int LastReadBytes { get; private set; }
    public string Diagnostic { get => diagnostic; private set { diagnostic = value; Changed(); } }
    public string? SelectedStageId { get => selectedStage; set { if (updatingChoices || selectedStage == value) return; selectedStage = value; Changed(); Changed(nameof(CanOpenFile)); RefreshLines(true); } }
    public int? SelectedAttempt { get => selectedAttempt; set { if (updatingChoices || selectedAttempt == value) return; selectedAttempt = value; Changed(); RefreshLines(true); } }
    public string Search { get => search; set { value = value.Length > 256 ? value[..256] : value; if (search == value) return; search = value; Changed(); RefreshLines(true); } }
    public bool AutoScroll { get => autoScroll; set { if (autoScroll == value) return; autoScroll = value; Changed(); if (value) RefreshLines(true); } }
    public bool CanOpenFile => selectedStage is not null && observation?.StageLogs.Any(log => log.StepId == selectedStage) == true;
    public event Action? RowsChanged;

    public RunLogViewModel(IReadOnlyList<string>? sensitiveValues = null)
    {
        reader = new(sensitiveValues);
        secrets = (sensitiveValues ?? []).SelectMany(value => new[] { value }.Concat(value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries))).Where(value => value.Length != 0)
            .Distinct(StringComparer.Ordinal).OrderByDescending(value => value.Length).ToArray();
    }

    public void UpdateObservation(RunObservation current)
    {
        if (observation?.Root != current.Root)
        { lines.Clear(); VisibleLines.Clear(); cursors.Clear(); reader = new(secrets); nextSource = 0; selectedStage = null; selectedAttempt = null; }
        observation = current;
        var choices = current.StageLogs.Select(log => new LogStageChoice(log.StepId,
            Mask(current.Plan.FirstOrDefault(stage => stage.Id == log.StepId)?.Name ?? log.StepId))).ToArray();
        if (!Stages.Skip(1).SequenceEqual(choices))
        {
            var previous = selectedStage;
            updatingChoices = true;
            Stages.Clear(); Stages.Add(new(null, "Все этапы")); foreach (var choice in choices) Stages.Add(choice);
            updatingChoices = false;
            selectedStage = previous is not null && choices.Any(choice => choice.Id == previous) ? previous : null;
            Changed(nameof(SelectedStageId));
        }
        Changed(nameof(CanOpenFile));
        RefreshLines();
    }

    public async Task ReadNextPageAsync(CancellationToken ct)
    {
        if (reading || observation is not { } run) return;
        reading = true; LastReadBytes = 0;
        try
        {
            var logs = run.StageLogs.ToArray();
            if (logs.Length == 0) return;
            var count = Math.Min(4, logs.Length);
            for (var index = 0; index < count; index++)
            {
                var metadata = logs[(nextSource + index) % logs.Length];
                if (!cursors.TryGetValue(metadata.StepId, out var cursor))
                {
                    if (cursors.Count >= 4096) { Diagnostic = "Слишком много журналов запуска."; return; }
                    cursors[metadata.StepId] = cursor = new();
                }
                try
                {
                    var path = GetOpenablePath(metadata.StepId);
                    var page = await reader.ReadPageAsync(path!, cursor.Offset, (128 * 1024) / count, ct, metadata.Lifecycle == "completed");
                    if (!ReferenceEquals(observation, run) && observation?.Root != run.Root) return;
                    LastReadBytes += page.BytesRead;
                    if (page.WasReset)
                    { lines.RemoveAll(line => line.StageId == metadata.StepId); cursor.Pending.Clear(); cursor.Attempt = null; cursor.Timing = null; cursor.Oversized = false; }
                    cursor.Offset = page.NextOffset;
                    foreach (var character in page.Text)
                    {
                        if (character == '\n') Emit(cursor, metadata.StepId, run);
                        else if (!cursor.Oversized)
                        {
                            if (cursor.Pending.Length == 64 * 1024) { cursor.Pending.Clear(); cursor.Oversized = true; }
                            else cursor.Pending.Append(character);
                        }
                    }
                    if (page.IsEndOfFile && metadata.Lifecycle == "completed" && (cursor.Oversized || cursor.Pending.Length != 0)) Emit(cursor, metadata.StepId, run);
                    Diagnostic = "";
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException)
                { Diagnostic = metadata.Lifecycle == "opening" ? "Журнал ещё не создан" : "Не удалось обновить журнал. Повторите чтение."; }
            }
            nextSource = (nextSource + count) % logs.Length;
            RefreshLines(); Changed(nameof(LastReadBytes));
        }
        finally { reading = false; }
    }

    private void Emit(LogCursor cursor, string stageId, RunObservation run)
    {
        var text = cursor.Oversized ? "Строка журнала превышает допустимый размер." : cursor.Pending.ToString().TrimEnd('\r');
        cursor.Pending.Clear(); cursor.Oversized = false;
        DateTimeOffset? timestamp = null;
        var separator = text.IndexOf(' ');
        if (separator > 0 && DateTimeOffset.TryParse(text[..separator], CultureInfo.InvariantCulture, DateTimeStyles.None, out var time)) timestamp = time;
        var marker = AttemptStart().Match(text);
        if (timestamp is not null && marker.Success && int.TryParse(marker.Groups[1].Value, out var attempt))
        { cursor.Attempt = attempt; cursor.Timing = new(attempt, timestamp.Value, null); }
        var end = AttemptEnd().Match(text);
        if (timestamp is not null && end.Success && cursor.Timing is { } timing && int.TryParse(end.Groups[1].Value, out var ended) && ended == timing.Number && timestamp >= timing.StartedAt)
            cursor.Timing = timing with { EndedAt = timestamp };
        if (lines.Count == 2000) lines.RemoveAt(0);
        lines.Add(new(timestamp, stageId, Mask(run.Plan.FirstOrDefault(stage => stage.Id == stageId)?.Name ?? stageId), cursor.Attempt,
            timestamp is not null ? text[(separator + 1)..] : text));
    }

    private void RefreshLines(bool force = false)
    {
        var choices = lines.Where(line => selectedStage is null || line.StageId == selectedStage).Select(line => line.Attempt)
            .OfType<int>().Distinct().Order().Select(number => new LogAttemptChoice(number, $"Попытка {number}")).ToArray();
        if (!Attempts.Skip(1).SequenceEqual(choices))
        { updatingChoices = true; Attempts.Clear(); Attempts.Add(new(null, "Все попытки")); foreach (var choice in choices) Attempts.Add(choice); updatingChoices = false; }
        if (selectedAttempt is not null && !choices.Any(choice => choice.Number == selectedAttempt)) selectedAttempt = null;
        Changed(nameof(SelectedAttempt));
        if (!autoScroll && !force) return;
        var desired = lines.Where(line => (selectedStage is null || line.StageId == selectedStage) &&
            (selectedAttempt is null || line.Attempt == selectedAttempt) && (search.Length == 0 || line.Text.Contains(search, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (VisibleLines.SequenceEqual(desired)) return;
        if (VisibleLines.Count<=desired.Length && VisibleLines.SequenceEqual(desired.Take(VisibleLines.Count)))
        {
            foreach (var line in desired.Skip(VisibleLines.Count)) VisibleLines.Add(line);
        }
        else
        {
            VisibleLines.Clear();
            foreach (var line in desired) VisibleLines.Add(line);
        }
        RowsChanged?.Invoke();
    }

    public string CopyVisibleText() => string.Join(Environment.NewLine, VisibleLines.Select(line => $"{line.Caption} · {line.Text}"));
    public void UserScrolledUp() => AutoScroll = false;
    public void JumpToLatest() { AutoScroll = true; RefreshLines(true); RowsChanged?.Invoke(); }
    public AttemptTiming? AttemptFor(string stageId) => cursors.TryGetValue(stageId, out var cursor) ? cursor.Timing : null;
    public string? GetOpenablePath(string? stageId)
    {
        if (observation is not { } run || stageId is null) return null;
        var metadata = run.StageLogs.SingleOrDefault(log => log.StepId == stageId) ?? throw new IOException("Журнал этапа не выбран.");
        if (!RunReader.SafeRelative(metadata.RelativePath)) throw new IOException("Недопустимый путь журнала.");
        var path = Path.GetFullPath(metadata.RelativePath, run.Root);
        if (!path.StartsWith(Path.TrimEndingDirectorySeparator(run.Root) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            Path.GetExtension(path) is not (".log" or ".txt") || !ProjectCatalog.FinalPath(run.Root).Equals(run.Root, StringComparison.OrdinalIgnoreCase) ||
            !ProjectCatalog.FinalPath(path).Equals(path, StringComparison.OrdinalIgnoreCase)) throw new IOException("Путь журнала изменился.");
        return path;
    }
    private string Mask(string text) { foreach (var secret in secrets) text = text.Replace(secret, "[скрыто]", StringComparison.Ordinal); return text; }
    private sealed class LogCursor { public long Offset; public StringBuilder Pending { get; } = new(); public int? Attempt; public AttemptTiming? Timing; public bool Oversized; }
    [GeneratedRegex(@"\A\S+ \[ПОПЫТКА\] Начало: ([1-9][0-9]{0,7}) из максимум [1-9][0-9]*\z", RegexOptions.CultureInvariant)]
    private static partial Regex AttemptStart();
    [GeneratedRegex(@"\A\S+ \[ПОПЫТКА\] Конец: ([1-9][0-9]{0,7}) из максимум [1-9][0-9]*; результат=.+; длительность=.+\z", RegexOptions.CultureInvariant)]
    private static partial Regex AttemptEnd();
    public event PropertyChangedEventHandler? PropertyChanged;
    private void Changed([CallerMemberName] string? name = null) => PropertyChanged?.Invoke(this, new(name));
}
