using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Views;

public sealed partial class DockerViewModel
{
    public string TargetProfileName => profile?.Name ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["default_profile"]) ?? "Основной";
    private string EffectiveImageVariable
    {
        get
        {
            var match = System.Text.RegularExpressions.Regex.Match(ProfileImage(TargetProfileName), @"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z");
            return match.Success ? match.Groups[1].Value : variable;
        }
    }
    public string ApplicationTarget => $"Профиль Docker: {SafeReference(TargetProfileName)} · переменная: {EffectiveImageVariable}";
    public string PendingImageMessage => Reference.Length != 0 && CurrentReference != Reference
        ? $"Этот образ станет образом для CI после успешной сборки или скачивания. Сейчас для запуска: {CurrentReference}." : "";
    public string ApplicationImpact
    {
        get
        {
            var profiles = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator").ReadValue(["profiles"]) as JsonObject;
            var affected = (profiles?.Select(pair => pair.Key) ?? []).Append(TargetProfileName).Distinct()
                .Where(name => ProfileImage(name) == "${" + EffectiveImageVariable + "}").Select(SafeReference).Where(name => name.Length != 0).ToArray();
            return affected.Length > 1 ? "Общая переменная образа: " + string.Join(", ", affected) : "";
        }
    }
    public Func<string, Task<bool>> ConfirmImageApplication { get; set; } = _ => Task.FromResult(false);
    public Func<string?> RunTargetProfile { get; set; } = () => null;
    public string RunTargetSummary
    {
        get
        {
            var name = RunTargetProfile();
            if (name is null) return "";
            var image = ResolvedProfileImage(name);
            return $"Образ запуска CI: {SafeReference(name)} · {SafeReference(image)}";
        }
    }
    private string ResolvedProfileImage(string name)
    {
        var image = ProfileImage(name);
        var match = System.Text.RegularExpressions.Regex.Match(image, @"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z");
        if (match.Success) image = IsSecretVariable(match.Groups[1].Value) ? "[скрыто]" : environment.ReadValue(match.Groups[1].Value) ?? "Не задан";
        return image.Length == 0 ? "Не задан" : SafeReference(image).Length == 0 ? "[скрыто]" : image;
    }
    private string ProfileImage(string name) => documents.ReadYamlScalar(documents.ConfigurationPath, ["profiles", name, "executor", "image"])
        ?? documents.ReadYamlScalar(documents.ConfigurationPath, ["executor", "image"]) ?? "";
    internal void RefreshTarget() { Changed(nameof(ApplicationTarget)); Changed(nameof(ApplicationImpact)); Changed(nameof(RunTargetSummary)); Changed(nameof(PendingImageMessage)); }
    private async Task<bool> ConfirmApplyAsync(string imageReference)
    {
        var next = RunTargetProfile(); var mismatch = next is not null && next != TargetProfileName;
        if (!mismatch && (CurrentReference == imageReference || ApplicationImpact.Length == 0)) return true;
        return await ConfirmImageApplication("Использовать образ для CI?\n" + imageReference + "\n\n" +
            string.Join("\n", new[] { ApplicationTarget, RunTargetSummary, ApplicationImpact }.Where(line => line.Length != 0)) +
            "\n\nНастройки выбора образа будут обновлены для указанных профилей.");
    }
}
