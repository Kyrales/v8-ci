using System.IO;
using System.Text;
using System.Security.Cryptography;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Runs;

public sealed class CleanService(OperationRegistry registry) : IDisposable
{
    private OperationSnapshot? previewOwner;
    private bool busy;
    private string? previewExecutableHash;
    public CleanPreview? Report { get; private set; }
    public bool CanDelete => !busy && Report?.CanDelete == true && previewOwner is not null;
    public event Action<CliOutput>? Output;
    public void Invalidate() { previewOwner = null; previewExecutableHash = null; Report = null; }
    public Task<CleanPreview> PreviewAsync(OperationSnapshot snapshot, CancellationToken ct)
        => ExecuteAsync(snapshot, true, ct);
    public Task<CleanPreview> DeleteAsync(OperationSnapshot snapshot, CancellationToken ct)
    {
        if (!CanDelete || previewOwner is not { } previous || previous.Project != snapshot.Project ||
            previous.Executable != snapshot.Executable || previous.WorkingDirectory != snapshot.WorkingDirectory ||
            !previous.Arguments.Where(value => value != "--dry-run").SequenceEqual(snapshot.Arguments) ||
            previous.FileHashes.Count != snapshot.FileHashes.Count || previous.FileHashes.Any(pair => snapshot.FileHashes.GetValueOrDefault(pair.Key) != pair.Value) ||
            previous.Environment.Count != snapshot.Environment.Count || previous.Environment.Any(pair => snapshot.Environment.GetValueOrDefault(pair.Key) != pair.Value))
            throw new InvalidOperationException("Настройки изменились. Обновите предварительный просмотр очистки.");
        return ExecuteAsync(snapshot, false, ct);
    }
    private async Task<CleanPreview> ExecuteAsync(OperationSnapshot snapshot, bool preview, CancellationToken ct)
    {
        if (busy || snapshot.Kind != OperationKind.Clean || !snapshot.Arguments.Contains("--json") ||
            snapshot.Arguments.Contains("--gui-events") || snapshot.Arguments.Contains("--gui-control") ||
            snapshot.Arguments.Contains("--dry-run") != preview) throw new InvalidOperationException("Проверьте команду очистки.");
        await using var executable = new FileStream(snapshot.Executable, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, FileOptions.Asynchronous);
        var executableHash = Convert.ToHexString(await SHA256.HashDataAsync(executable, ct));
        if (!preview && executableHash != previewExecutableHash) throw new IOException("CLI изменился. Обновите предварительный просмотр.");
        busy = true; Invalidate(); bool reserved = false; CliInvocation? child = null; int? exit = null;
        try
        {
            await registry.ReserveAsync(snapshot, ct); reserved = true;
            child = await new CliClient().StartAsync(snapshot, ct); registry.AttachProcess(snapshot.Id, child.Identity);
            var text = new StringBuilder(); var errors = new Queue<string>();
            // A launched sweep must be observed to completion; GUI never deletes files itself.
            await foreach (var line in child.Output.ReadAllAsync())
            {
                Output?.Invoke(line);
                if (line.Stream == CliOutputStream.StandardError)
                { errors.Enqueue(line.Text); if (errors.Count > 4) errors.Dequeue(); }
                if (line.Stream == CliOutputStream.StandardOutput)
                {
                    if (text.Length + line.Text.Length > 4 * 1024 * 1024) throw new IOException("Отчёт очистки слишком большой.");
                    text.AppendLine(line.Text);
                }
            }
            exit = await child.Completion;
            if (child.DroppedOutputLines != 0) throw new IOException("Отчёт очистки получен не полностью.");
            CleanPreview report;
            try { report = CleanPreview.Parse(text.ToString()); }
            catch (System.Text.Json.JsonException failure)
            { throw new IOException("CLI не вернул допустимый отчёт очистки." + (errors.Count == 0 ? "" : "\n" + string.Join("\n", errors)), failure); }
            if (report.DryRun != preview || exit != 0 && report.Complete) throw new IOException("CLI не подтвердил результат очистки.");
            Report = report;
            if (exit == 0 && report.CanDelete) { previewOwner = snapshot; previewExecutableHash = executableHash; }
            return report;
        }
        finally
        {
            try
            {
                if (child is not null) exit ??= await child.Completion;
                if (reserved) registry.Release(snapshot.Id, exit);
            }
            finally { busy = false; }
        }
    }
    public void Dispose() { if (!busy) Invalidate(); }
}
