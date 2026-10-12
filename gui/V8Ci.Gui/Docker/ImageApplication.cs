using System.IO;
using System.Text.RegularExpressions;
using System.Text.Json.Nodes;
using V8Ci.Gui.Configuration;
using V8Ci.Gui.Security;
using V8Ci.Gui.Execution;

namespace V8Ci.Gui.Docker;

public sealed class ImageApplication(EnvironmentWorkspace environment, string? profile, ImageSettings settings)
{
    public void PrepareApply(DocumentSet documents, string variableName, DockerImage image)
    {
        var document = documents.Get(documents.ConfigurationPath);
        if (document.IsReadOnly || !document.IsSyntaxValid || !documents.Documents.Any(file => file.Path == environment.ProtectedPath) || !environment.Current.IsValid)
            throw new IOException("Исправьте настройки проекта и окружения перед применением образа.");
        var selectedProfile = profile ?? documents.ReadYamlScalar(document.Path, ["default_profile"]);
        if (selectedProfile is not null && new ConfigurationForm(documents, document.Path, "orchestrator").ReadValue(["profiles", selectedProfile]) is not JsonObject)
            throw new InvalidOperationException("Выберите существующий профиль Docker.");
        string[] keys = selectedProfile is not null && documents.ReadYamlScalar(document.Path, ["profiles", selectedProfile, "executor", "type"]) is not null
            ? ["profiles", selectedProfile, "executor"] : ["executor"];
        if (documents.ReadYamlScalar(document.Path, [.. keys, "type"]) != "docker") throw new InvalidOperationException("Выберите профиль Docker.");
        var previous = documents.ReadYamlScalar(document.Path, [.. keys, "image"]);
        var reference = previous is null ? Match.Empty : Regex.Match(previous, @"\A\$\{([A-Za-z_][A-Za-z0-9_]*)\}\z", RegexOptions.CultureInvariant);
        if (reference.Success) variableName = reference.Groups[1].Value;
        if (!EnvDocument.ValidName(variableName) || image.SizeBytes < 0 ||
            !Regex.IsMatch(image.Id, @"\Asha256:[a-f0-9]{64}\z", RegexOptions.CultureInvariant) ||
            !Regex.IsMatch(image.Reference, @"\A[a-zA-Z0-9][a-zA-Z0-9._/:-]*(?:@sha256:[a-fA-F0-9]{64})?\z", RegexOptions.CultureInvariant))
            throw new ArgumentException("Выберите проверенный образ Docker и имя переменной окружения.");
        if (SensitiveValuesCollector.IsSecretVariable(documents, environment, variableName) || SensitiveValuesCollector.ContainsSecret(documents, environment, image.Reference))
            throw new InvalidOperationException("Переменная образа занята защищённым значением. Выберите другую переменную или исправьте ссылку профиля.");
        settings.RecordAppliedImage(selectedProfile, image);
        environment.Set(variableName, EnvValueKind.Value, image.Reference);
        if (previous != "${" + variableName + "}")
        {
            documents.SetYamlValue(document.Path, [.. keys, "image"], "${" + variableName + "}");
            documents.ProposeRewrite(document.Path, document.Draft);
        }
    }
}
