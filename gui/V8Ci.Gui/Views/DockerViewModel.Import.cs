using System.IO;
using System.Text.Json;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Views;

public sealed partial class DockerViewModel
{
    public async Task<LegacyBuildEnvDraft?> ImportComponentParametersAsync(string envPath, string workingDirectory, CancellationToken ct)
    {
        if (!InputsEditable) return null;
        busy = true; Error = null; StateChanged();
        try
        {
            var source = documents;
            var settingsHash = settings.Document.DraftHash;
            using var reader = new StreamReader(new FileStream(envPath, FileMode.Open, FileAccess.Read, FileShare.Read));
            var buffer = new char[LegacyBuildEnvImport.MaximumCharacters + 1]; var length = 0;
            while (length < buffer.Length)
            {
                var count = await reader.ReadAsync(buffer.AsMemory(length), ct);
                if (count == 0) break; length += count;
            }
            var draft = LegacyBuildEnvImport.Parse(new string(buffer, 0, length), workingDirectory, settings.Read()["tag"]?.GetValue<string>());
            var secrets = draft.Credentials.Values.Where(value => value.Length != 0).ToArray();
            if (draft.Fields.Values.Any(value => SafeReference(value) != value || secrets.Any(secret => value.Contains(secret, StringComparison.Ordinal))))
                throw new IOException("Закрытое значение найдено в общих настройках. Проверьте файл импорта.");
            var workspace = await LoadBuildEnvironmentAsync(ct);
            if (!ReferenceEquals(source, documents) || settingsHash != settings.Document.DraftHash || registry.Active.Any(record => record.Project.Id == source.Project.Id))
                throw new IOException("Проект или настройки изменились во время импорта.");
            foreach (var pair in draft.Credentials) workspace.Set(pair.Key, pair.Value.Length == 0 ? EnvValueKind.Empty : EnvValueKind.SecretReference, pair.Value);
            foreach (var pair in draft.Fields) settings.Set(pair.Key, pair.Value);
            foreach (var pair in draft.Flags) settings.Set(pair.Key, pair.Value);
            LoadSettings(); buildEnvironment = workspace;
            Status = "Параметры импортированы · сохраните изменения";
            return draft;
        }
        catch (OperationCanceledException) { Status = "Импорт отменён"; return null; }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException or JsonException)
        { Error = SafeReference(error.Message) == error.Message ? error.Message : "Не удалось импортировать параметры сборки."; return null; }
        finally { busy = false; StateChanged(); }
    }
}
