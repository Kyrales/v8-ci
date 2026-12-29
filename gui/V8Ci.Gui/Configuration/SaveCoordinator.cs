using System.IO;

namespace V8Ci.Gui.Configuration;

public sealed record SaveResult(bool Success, IReadOnlyList<string> WrittenPaths, IReadOnlyList<string> Diagnostics);

public sealed class SaveCoordinator
{
    private static readonly SemaphoreSlim SaveGate = new(1, 1);
    private readonly string backupRoot;
    internal string BackupRoot => backupRoot;
    private readonly Func<string, string, CancellationToken, Task> replace;

    public SaveCoordinator(string? backupRoot = null, Func<string, string, CancellationToken, Task>? replace = null)
    {
        this.backupRoot = backupRoot ?? V8Ci.Gui.Storage.UserStorage.PathFor("service/backups");
        this.replace = replace ?? ReplaceAsync;
    }

    public Task<SaveResult> SaveAsync(DocumentSet documents, IReadOnlySet<string> lockedPaths, CancellationToken ct) =>
        SaveCoreAsync(documents, lockedPaths, null, false, false, ct);

    public Task<SaveResult> SaveOnlyAsync(DocumentSet documents, IReadOnlySet<string> lockedPaths, IReadOnlySet<string> selectedPaths, CancellationToken ct) =>
        SaveCoreAsync(documents, lockedPaths, selectedPaths, false, false, ct);

    internal async Task<string> PrepareOnlyAsync(DocumentSet documents, IReadOnlySet<string> lockedPaths, IReadOnlySet<string> selectedPaths, CancellationToken ct)
    {
        if (documents.HasUnresolvedWrites) throw new IOException("Сначала завершите восстановление предыдущего сохранения.");
        var result = await SaveCoreAsync(documents, lockedPaths, selectedPaths, true, true, ct);
        if (!result.Success || documents.RecoveryPath is null) throw new IOException(string.Join("; ", result.Diagnostics.DefaultIfEmpty("Нет подготовленных изменений профиля.")));
        return documents.RecoveryPath;
    }

    internal Task<SaveResult> WritePreparedAsync(DocumentSet documents, CancellationToken ct)
    {
        if (documents.Recovery is not { } packet) throw new IOException("Не найден пакет сохранения профиля.");
        foreach (var file in packet.Files)
            if (ConfigurationDocument.Hash(documents.Get(file.Path).EncodeDraft()) != ConfigurationDocument.Hash(file.Desired))
                return Task.FromResult(new SaveResult(false, [], ["Черновик профиля изменился после подготовки."]));
        return SaveCoreAsync(documents, new HashSet<string>(), packet.Files.Select(file => file.Path).ToHashSet(StringComparer.OrdinalIgnoreCase), false, true, ct);
    }

    internal async Task CompletePreparedAsync(DocumentSet documents, CancellationToken ct)
    {
        await SaveGate.WaitAsync(ct);
        try
        {
            if (documents.Recovery is not { } packet) throw new IOException("Не найден пакет сохранения профиля.");
            foreach (var file in packet.Files)
                if (RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(file.Path, ct)) != RecoveryJournal.Hash(file.Desired))
                    throw new IOException("Профиль изменился после сохранения. Восстановление сохранено.");
            RecoveryJournal.Archive(documents);
        }
        finally { SaveGate.Release(); }
    }

    private async Task<SaveResult> SaveCoreAsync(DocumentSet documents, IReadOnlySet<string> lockedPaths,
        IReadOnlySet<string>? selectedPaths, bool prepareOnly, bool retainJournal, CancellationToken ct)
    {
        await SaveGate.WaitAsync(ct);
        var written = new List<string>();
        try
        {
            if (selectedPaths is null && !await documents.RefreshRunnerReferencesAsync(ct, retainDetachedDrafts: true).ConfigureAwait(false))
                return Failure(documents, written, "Проверьте исходный текст и несохранённые связанные документы.");
            if (documents.HostPolicy is { } policy && !await policy.PrepareSaveAsync(ct).ConfigureAwait(false))
                return Failure(documents, written, policy.Diagnostic ?? "Проверьте настройки политики.");
            var selected = selectedPaths?.Select(DocumentPaths.Canonical).ToHashSet(StringComparer.OrdinalIgnoreCase);
            if (selected is not null && (selected.Count == 0 || selected.Any(path => !documents.Documents.Any(document => document.Path.Equals(path, StringComparison.OrdinalIgnoreCase)))))
                return Failure(documents, written, "Не определён целевой документ профиля.");
            if (selected is not null && documents.Recovery is { } prior && prior.Files.Any(file => !selected.Contains(file.Path)))
                return Failure(documents, written, "Пакет восстановления относится к другой операции.");
            if (selected is null || selected.Contains(documents.ConfigurationPath)) documents.PrepareSchemaVersionForSave();
            var dirty = documents.Documents.Where(d => d.IsDirty && (selected is null || selected.Contains(d.Path))).OrderBy(d => d.Role)
                .ThenBy(d => d.Path, StringComparer.OrdinalIgnoreCase).ToArray();
            if (documents.HasUnresolvedWrites && dirty.Length == 0)
                return Failure(documents, written, "Пакет записан не полностью. Восстановите файлы или согласуйте изменения.");
            if (dirty.Any(document => document.Role == DocumentRole.Orchestrator) &&
                FieldValidation.ValidateDetailed(documents).FirstOrDefault(issue => issue.IsGatewayError) is { } gatewayError)
                return Failure(documents, written, gatewayError.DisplayMessage);
            var snapshots = dirty.ToDictionary(d => d.Path, d => d.EncodeDraft(), StringComparer.OrdinalIgnoreCase);
            foreach (var document in dirty)
            {
                if (!document.CanSave) return Failure(documents, written, "Исправьте документ или подтвердите различия: " + document.Path);
                if (document.Role == DocumentRole.Orchestrator &&
                    ProjectFieldBinding.ContainsLiteralSecret(FieldValidation.ToJson(document.YamlRoot)))
                    return Failure(documents, written, "Замените пароли и токены в v8ci.yaml ссылками на переменные окружения.");
                foreach (var locked in lockedPaths)
                    if (string.Equals(DocumentPaths.Canonical(locked), document.Path, StringComparison.OrdinalIgnoreCase))
                        return Failure(documents, written, "Файл используется выполняющейся операцией: " + document.Path);
            }
            foreach (var document in documents.Documents.Where(document => selected is null || selected.Contains(document.Path)))
                if (!await MatchesOriginalAsync(document, ct).ConfigureAwait(false))
                { document.MarkConflict(); return Failure(documents, written, "Файл изменён вне приложения: " + document.Path); }
            if (documents.HasUnresolvedWrites && documents.Recovery is null)
                return Failure(documents, written, "Сначала восстановите состояние незавершённого сохранения.");
            if (documents.Recovery is { } pending)
                foreach (var entry in pending.Files)
                {
                    var current = RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(entry.Path, ct).ConfigureAwait(false));
                    if (current != RecoveryJournal.Hash(entry.Before) && current != RecoveryJournal.Hash(entry.Desired))
                        return Failure(documents, written, "Файл изменён вне приложения: " + entry.Path);
                }
            if (dirty.Length == 0) return documents.HostPolicy?.AfterSave() == false ? new(false, [], [documents.HostPolicy.Diagnostic!]) : new(true, [], []);
            var recoveryEntries = documents.Recovery?.Files.ToDictionary(f => f.Path, StringComparer.OrdinalIgnoreCase)
                ?? new Dictionary<string, RecoveryEntry>(StringComparer.OrdinalIgnoreCase);
            foreach (var document in dirty)
                recoveryEntries[document.Path] = new(document.Path, document.Role,
                    recoveryEntries.TryGetValue(document.Path, out var previous) ? previous.Before : document.OriginalBytes,
                    snapshots[document.Path]);
            await RecoveryJournal.WriteAsync(documents, new(1, documents.Project.Id, documents.ConfigurationPath,
                recoveryEntries.Values.ToArray()), backupRoot, ct).ConfigureAwait(false);
            if (prepareOnly) return new(true, [], []);
            foreach (var document in dirty)
            {
                ct.ThrowIfCancellationRequested();
                if (documents.HostPolicy?.ExternalMatchesPreview == false)
                    return Failure(documents, written, "Внешняя политика изменилась во время сохранения.");
                if (!await MatchesOriginalAsync(document, ct).ConfigureAwait(false))
                { document.MarkConflict(); return Failure(documents, written, "Файл изменён вне приложения: " + document.Path); }
                var bytes = snapshots[document.Path];
                var parent = Path.GetDirectoryName(document.Path)!;
                Directory.CreateDirectory(parent);
                var temporary = Path.Combine(parent, ".v8-ci-gui-" + Guid.NewGuid() + ".tmp");
                try
                {
                    await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                    { await stream.WriteAsync(bytes, ct).ConfigureAwait(false); stream.Flush(true); }
                    await replace(temporary, document.Path, ct).ConfigureAwait(false);
                    written.Add(document.Path);
                    var actual = await DocumentSet.ReadBytesAsync(document.Path, ct).ConfigureAwait(false);
                    if (actual is null || ConfigurationDocument.Hash(actual) != ConfigurationDocument.Hash(bytes))
                    {
                        document.MarkConflict();
                        return Failure(documents, written, "Файл изменён во время сохранения: " + document.Path);
                    }
                    document.MarkSaved(bytes);
                }
                catch (Exception error) when (error is IOException or UnauthorizedAccessException)
                {
                    documents.HasUnresolvedWrites = true;
                    documents.Notify();
                    return Failure(documents, written, "Не удалось сохранить файл: " + document.Path);
                }
                finally { if (File.Exists(temporary)) File.Delete(temporary); }
            }
            foreach (var entry in recoveryEntries.Values)
                if (RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(entry.Path, ct).ConfigureAwait(false)) != RecoveryJournal.Hash(entry.Desired))
                    return Failure(documents, written, "Файл изменён во время сохранения: " + entry.Path);
            if (documents.HostPolicy?.ExternalMatchesPreview == false)
                return Failure(documents, written, "Внешняя политика изменилась во время сохранения.");
            if (!retainJournal) RecoveryJournal.Archive(documents);
            // The packet is already verified and committed. Cancellation during this
            // read-only refresh must not turn it into an unresolved write without a journal.
            if (selectedPaths is null) await documents.RefreshRunnerReferencesAsync(CancellationToken.None).ConfigureAwait(false);
            if (documents.HostPolicy?.AfterSave() == false) return new(false, written.AsReadOnly(), [documents.HostPolicy.Diagnostic!]);
            return new(true, written.AsReadOnly(), []);
        }
        catch (OperationCanceledException)
        {
            if (written.Count > 0) { documents.HasUnresolvedWrites = true; documents.Notify(); }
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or System.Security.Cryptography.CryptographicException)
        { return Failure(documents, written, "Не удалось проверить или сохранить пакет документов."); }
        finally { SaveGate.Release(); }
    }

    public async Task<SaveResult> RestoreAsync(DocumentSet documents, IReadOnlySet<string> lockedPaths, CancellationToken ct)
    {
        await SaveGate.WaitAsync(ct);
        var written = new List<string>();
        try
        {
            if (documents.Recovery is not { } packet)
                return Failure(documents, written, "Нет доступного пакета восстановления.");
            foreach (var entry in packet.Files)
            {
                if (!string.Equals(DocumentPaths.Canonical(entry.Path), entry.Path, StringComparison.OrdinalIgnoreCase) ||
                    lockedPaths.Any(p => string.Equals(DocumentPaths.Canonical(p), entry.Path, StringComparison.OrdinalIgnoreCase)))
                    return Failure(documents, written, "Файл недоступен для восстановления: " + entry.Path);
                var current = RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(entry.Path, ct).ConfigureAwait(false));
                if (current != RecoveryJournal.Hash(entry.Before) && current != RecoveryJournal.Hash(entry.Desired))
                    return Failure(documents, written, "Файл изменён вне приложения: " + entry.Path);
            }
            foreach (var entry in packet.Files)
            {
                ct.ThrowIfCancellationRequested();
                var current = RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(entry.Path, ct).ConfigureAwait(false));
                if (current != RecoveryJournal.Hash(entry.Before))
                {
                    if (current != RecoveryJournal.Hash(entry.Desired))
                        return Failure(documents, written, "Файл изменён вне приложения: " + entry.Path);
                    if (entry.Before is null) File.Delete(entry.Path);
                    else
                    {
                        var temporary = entry.Path + "." + Guid.NewGuid() + ".tmp";
                        try
                        {
                            await using (var stream = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.Asynchronous))
                            { await stream.WriteAsync(entry.Before, ct).ConfigureAwait(false); stream.Flush(true); }
                            await replace(temporary, entry.Path, ct).ConfigureAwait(false);
                        }
                        finally { if (File.Exists(temporary)) File.Delete(temporary); }
                    }
                    written.Add(entry.Path);
                }
                if (RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(entry.Path, ct).ConfigureAwait(false)) != RecoveryJournal.Hash(entry.Before))
                    return Failure(documents, written, "Файл изменён во время восстановления: " + entry.Path);
                documents.Get(entry.Path).MarkRestored(entry.Before);
            }
            foreach (var entry in packet.Files)
                if (RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(entry.Path, ct).ConfigureAwait(false)) != RecoveryJournal.Hash(entry.Before))
                    return Failure(documents, written, "Файл изменён во время восстановления: " + entry.Path);
            RecoveryJournal.Archive(documents);
            return new(true, written.AsReadOnly(), []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return Failure(documents, written, "Не удалось восстановить пакет документов."); }
        finally { SaveGate.Release(); }
    }

    public async Task<RecoveryReview> ReviewRecoveryAsync(DocumentSet documents, CancellationToken ct)
    {
        if (!documents.HasUnresolvedWrites || documents.RecoveryPath is null) throw new InvalidOperationException();
        var files = new List<ExternalComparison>();
        foreach (var document in documents.Documents)
            files.Add(await documents.ReadExternalComparisonAsync(document.Path, ct).ConfigureAwait(false));
        return new(documents, RecoveryJournal.Hash(await File.ReadAllBytesAsync(documents.RecoveryPath, ct).ConfigureAwait(false)), files.ToArray());
    }

    public async Task<SaveResult> AcceptCurrentAsync(DocumentSet documents, RecoveryReview review,
        IReadOnlySet<string> lockedPaths, CancellationToken ct)
    {
        await SaveGate.WaitAsync(ct);
        try
        {
            if (review.Owner != documents || !documents.HasUnresolvedWrites || documents.RecoveryPath is null ||
                review.Files.Count != documents.Documents.Count ||
                review.Files.Any(f => !documents.Documents.Any(d => d.Path == f.Path)))
                return new(false, [], ["Состав документов изменился. Повторите просмотр."]);
            foreach (var file in review.Files)
            {
                if (documents.Get(file.Path).DraftHash != file.DraftHash ||
                    !string.Equals(DocumentPaths.Canonical(file.Path), file.Path, StringComparison.OrdinalIgnoreCase) ||
                    lockedPaths.Any(p => string.Equals(DocumentPaths.Canonical(p), file.Path, StringComparison.OrdinalIgnoreCase)) ||
                    RecoveryJournal.Hash(await DocumentSet.ReadBytesAsync(file.Path, ct).ConfigureAwait(false)) != RecoveryJournal.Hash(file.Bytes))
                    return new(false, [], ["Файл или черновик изменился либо используется операцией: " + file.Path]);
            }
            if (RecoveryJournal.Hash(await File.ReadAllBytesAsync(documents.RecoveryPath, ct).ConfigureAwait(false)) != review.JournalHash)
                return new(false, [], ["Состояние восстановления изменилось. Повторите просмотр."]);
            foreach (var file in review.Files) documents.Get(file.Path).MarkRestored(file.Bytes);
            RecoveryJournal.Archive(documents);
            return new(true, [], []);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        { return new(false, [], ["Не удалось принять текущее состояние файлов."]); }
        finally { SaveGate.Release(); }
    }

    private static async Task<bool> MatchesOriginalAsync(ConfigurationDocument document, CancellationToken ct)
    {
        if (!string.Equals(DocumentPaths.Canonical(document.Path), document.Path, StringComparison.OrdinalIgnoreCase)) return false;
        var bytes = await DocumentSet.ReadBytesAsync(document.Path, ct).ConfigureAwait(false);
        return document.OriginalHash == (bytes is null ? null : ConfigurationDocument.Hash(bytes));
    }
    private static Task ReplaceAsync(string temporary, string target, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (File.Exists(target)) File.Replace(temporary, target, null);
        else File.Move(temporary, target);
        return Task.CompletedTask;
    }
    private static SaveResult Failure(DocumentSet documents, List<string> written, string message)
    {
        if (written.Count > 0) { documents.HasUnresolvedWrites = true; documents.Notify(); }
        return new(false, written.AsReadOnly(), [message]);
    }
}
