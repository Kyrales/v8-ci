using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Views;

public sealed partial class DockerViewModel
{
    private ServerImageUpdateOperation? serverUpdate;
    private string? reviewedPostPush;
    public Func<string, Task<bool>> ConfirmPostPush { get; set; } = _ => Task.FromResult(false);
    public bool PostPushEnabled { get => settings.Read()["postPush"]?["enabled"]?.GetValue<bool>() ?? false; set { if (!InputsEditable) return; SetSetting(() => settings.Set("postPush.enabled", value)); PostPushChanged(); } }
    public string PostPushScriptPath { get => settings.Read()["postPush"]?["scriptPath"]?.GetValue<string>() ?? ""; set { if (!InputsEditable) return; SetSetting(() => settings.Set("postPush.scriptPath", value)); PostPushChanged(); } }
    public string PostPushLabel { get => settings.Read()["postPush"]?["label"]?.GetValue<string>() ?? "Сервер CI"; set { if (!InputsEditable) return; SetSetting(() => settings.Set("postPush.label", value)); PostPushChanged(); } }
    public string PostPushArgumentsText { get => string.Join("\n", ReadPostPushArguments()); set { if (!InputsEditable) return; SetSetting(() => settings.SetPostPushArguments(value.Replace("\r", "").Split('\n').Where(line => line.Length != 0))); PostPushChanged(); } }
    public string PostPushSummary => PostPushEnabled ? "После отправки: обновление сервера · " + SafeReference(PostPushLabel) : "";
    private string[] ReadPostPushArguments() => (settings.Read()["postPush"]?["arguments"] as JsonArray)?.Select(node => node?.GetValue<string>() ?? "").ToArray() ?? [];
    private void PostPushChanged()
    {
        reviewedPostPush = null;
        foreach (var name in new[] { nameof(PostPushEnabled), nameof(PostPushScriptPath), nameof(PostPushLabel), nameof(PostPushArgumentsText), nameof(PostPushSummary) }) Changed(name);
    }
    private sealed record PostPushPlan(string ScriptPath, string Hash, string[] Arguments, string Executable);
    private async Task<PostPushPlan?> PreparePostPushAsync(string image, CancellationToken ct)
    {
        if (!PostPushEnabled) return null;
        var root = Path.GetFullPath(documents.Project.RepositoryPath);
        var path = Path.GetFullPath(PostPushScriptPath, root);
        if (!path.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase) ||
            !Path.GetExtension(path).Equals(".ps1", StringComparison.OrdinalIgnoreCase)) throw new IOException("Выберите PowerShell-скрипт обновления внутри проекта.");
        var script = await new ScriptAdapter().ReviewAsync(documents.Project, path, ct);
        var arguments = ReadPostPushArguments().Select(value => value.Replace("{image}", image, StringComparison.Ordinal)).ToArray();
        if (arguments.Length > 64 || arguments.Any(value => value.Length > 4096 || value.Any(char.IsControl)) ||
            new[] { script.Path, PostPushLabel }.Concat(arguments).Any(value => SafeReference(value) != value))
            throw new IOException("Параметры обновления должны содержать только открытые значения без управляющих символов.");
        var fingerprint = System.Text.Json.JsonSerializer.Serialize(new { documents.Project.Id, script.Path, script.Hash, arguments });
        var plan = new PostPushPlan(script.Path, script.Hash, arguments, ScriptAdapter.FindPowerShell());
        if (reviewedPostPush != fingerprint)
        {
            if (!await ConfirmPostPush("Скрипт: " + script.Path + "\nSHA256: " + script.Hash + "\nПараметры (каждый отдельный):\n" + string.Join("\n", arguments) + "\n\nПосле публикации этот скрипт обновит сервер. Разрешить его запуск в этом сеансе?"))
                throw new OperationCanceledException("Запуск скрипта не подтверждён.", ct);
            reviewedPostPush = fingerprint;
        }
        return plan;
    }
    private async Task<bool> UpdateServerAfterPushAsync(OperationSnapshot owner, PostPushPlan plan, string imageId, CancellationToken ct)
    {
        var actual = await new ScriptAdapter().ReviewAsync(owner.Project, plan.ScriptPath, ct);
        if (actual.Hash != plan.Hash) throw new IOException("Скрипт обновления изменился после проверки; обновление сервера не запущено.");
        var hashes = owner.FileHashes.ToDictionary(pair => pair.Key, pair => pair.Value, StringComparer.OrdinalIgnoreCase);
        hashes[plan.ScriptPath] = plan.Hash;
        var snapshot = new OperationSnapshot(Guid.NewGuid(), owner.Project, OperationKind.DockerUpdate, plan.Executable,
            new[] { "-NoProfile", "-NonInteractive", "-File", plan.ScriptPath }.Concat(plan.Arguments.Select(value => value.Replace("{imageId}", imageId, StringComparison.Ordinal))).ToArray(), owner.WorkingDirectory,
            DockerRuntime.CreateHostEnvironment(owner.Environment), owner.LockedPaths.Append(plan.ScriptPath).Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            owner.SensitiveValues, hashes, cancelProcessTree: true);
        serverUpdate ??= new(registry);
        serverUpdate.Changed -= StateChanged; serverUpdate.Changed += StateChanged;
        serverUpdate.Output -= Append; serverUpdate.Output += Append;
        Status = "Образ отправлен · обновление сервера: " + SafeReference(PostPushLabel); StateChanged();
        var result = await serverUpdate.ExecuteAsync(snapshot, ct);
        Status = result.Succeeded ? "Образ отправлен в registry · сервер обновлён" : result.Uncertain ? "Образ отправлен · результат обновления сервера неизвестен" : "Образ отправлен · обновление сервера не выполнено";
        if (!result.Succeeded) Error = "Публикация выполнена. Проверьте журнал обновления сервера; повторная сборка образа не требуется.";
        return result.Succeeded;
    }
}
