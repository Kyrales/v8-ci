using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json.Nodes;
using V8Ci.Gui.Docker;

namespace V8Ci.Gui.Views;

public sealed class DockerBuildField(string key, string label, string defaultValue, string tooltip, ImageSettings settings, Func<bool> canEdit, Func<string, string> safeValue, Action changed) : INotifyPropertyChanged
{
    public string Key => key;
    public string Label => label;
    public string Tooltip => tooltip;
    public bool IsPath => key.StartsWith("distributions.", StringComparison.Ordinal) || key is "dockerfilePath" or "dockerignorePath" or "contextPath";
    public string Value
    {
        get { JsonNode? node = settings.Read(); foreach (var part in key.Split('.')) node = node?[part]; var value = node?.GetValue<string>() ?? defaultValue; return safeValue(value) == value ? value : "[скрыто]"; }
        set { if (!canEdit() || safeValue(value) != value) return; settings.Set(key, value); PropertyChanged?.Invoke(this, new(nameof(Value))); changed(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
public sealed class DockerBuildForm(ImageSettings settings, Func<bool> canEdit, Func<string, string> safeValue, Action changed) : INotifyPropertyChanged
{
    private DockerBuildField Field(string key, string label, string defaultValue, string tooltip) => new(key, label, defaultValue, tooltip, settings, canEdit, safeValue, changed);
    private IReadOnlyList<DockerBuildField>? identity, versions, inputs, recipePaths;
    private ObservableCollection<DockerContextInputRow>? customInputs;
    private DockerBuildField? contextPath;
    public DockerBuildField ContextPath => contextPath ??= Field("contextPath", "Каталог контекста", ".v8-ci/docker/context", "Для каждой сборки создаётся отдельный подкаталог. Исходные файлы сохраняются.");
    public IReadOnlyList<DockerBuildField> Identity => identity ??= [Field("registry", "Registry / namespace", "", "Например registry.gitflic.ru/project/rt-vt/onec-images"), Field("repository", "Repository", "", "Имя итогового CI-образа."), Field("tag", "Tag", "latest", "Тег образа, до 128 символов."), Field("baseImage", "Базовый Linux-образ", "ubuntu:22.04", "Шаблон: Ubuntu 22.04. Для другой базы выберите собственный Dockerfile." )];
    public IReadOnlyList<DockerBuildField> Versions => versions ??= [Field("onecVersion", "Версия 1С", "8.5.1.1522", "Linux x64, ветка 8.5.1."), Field("edtVersion", "Версия EDT", "2026.1.2", "Offline Linux x64, ветка 2026.1."), Field("runnerVersion", "Версия v8-runner", "0.11.2", "Готовый Linux x64 binary, ветка 0.11."), Field("seed", "Seed: file / server", "file", "file — 1Cv8.1CD; server — готовый .dt."), Field("packages", "Дополнительные пакеты", "", "Через пробел: curl, git, postgresql-client, unzip.")];
    public IEnumerable<DockerBuildField> PrimaryVersions => Versions.Where(item => item.Key != "packages");
    public IEnumerable<DockerBuildField> Extras => Identity.Concat(Versions.Where(item => item.Key == "packages"));
    public IReadOnlyList<DockerBuildField> Inputs => inputs ??= [Field("distributions.platform", "Дистрибутив 1С", "", "Локальный .run или ZIP с Linux-установщиком .run для x64."), Field("distributions.edt", "Дистрибутив EDT", "", "Локальный offline .tar.gz для Linux x64."), Field("distributions.runner", "v8-runner для Linux", "", "Готовый binary v8-runner."), Field("distributions.seed", "Seed-база", "", "1Cv8.1CD или .dt; каталог базы не копируется целиком.")];
    public IReadOnlyList<DockerBuildField> RecipePaths => recipePaths ??= [Field("dockerfilePath", "Dockerfile", ".v8-ci/docker/Dockerfile", "Явно выбранный Dockerfile, в том числе из другого репозитория."), Field("dockerignorePath", ".dockerignore", "", "Необязательно; правило применяется к подготовленному списку файлов.")];
    public ObservableCollection<DockerContextInputRow> CustomInputs
    {
        get
        {
            if (customInputs is not null) return customInputs;
            customInputs = [];
            if (settings.Read()["contextInputs"] is JsonArray nodes)
            {
                if (nodes.Count > 256) throw new InvalidOperationException("Слишком много файлов контекста.");
                foreach (var node in nodes) customInputs.Add(new DockerContextInputRow(node as JsonObject ?? throw new InvalidOperationException("Исправьте список файлов контекста."), canEdit, safeValue, SaveInputs));
            }
            return customInputs;
        }
    }
    public void AddContextFile(string path)
    {
        if (!canEdit() || safeValue(path) != path || CustomInputs.Count >= 256) return;
        CustomInputs.Add(new(new JsonObject { ["source"] = path, ["target"] = Path.GetFileName(path) }, canEdit, safeValue, SaveInputs)); SaveInputs();
    }
    public void RemoveContextFile(DockerContextInputRow row) { if (!canEdit()) return; CustomInputs.Remove(row); SaveInputs(); }
    private void SaveInputs() { settings.SetContextInputs(CustomInputs.Select(row => row.Node)); changed(); }
    public bool NoCache { get => Bool("noCache"); set => SetBool("noCache", value); }
    public bool PullBase { get => Bool("pullBase"); set => SetBool("pullBase", value); }
    public bool ApplyAfterBuild { get => Bool("applyAfterBuild"); set => SetBool("applyAfterBuild", value); }
    private bool Bool(string key) => settings.Read()[key]?.GetValue<bool>() ?? false;
    private void SetBool(string key, bool value, [CallerMemberName] string? property = null) { if (!canEdit()) return; settings.Set(key, value); PropertyChanged?.Invoke(this, new(property)); changed(); }
    public DockerBuildSettings Snapshot(string context, string method = "generated")
    {
        string Value(string key) => Identity.Concat(Versions).Concat(Inputs).Single(field => field.Key == key).Value;
        return new() { Method = method, DockerfilePath = RecipePaths[0].Value, DockerignorePath = RecipePaths[1].Value, ContextDirectory = ContextPath.Value,
            ContextInputs = CustomInputs.Select(row => new DockerContextInput(row.Source, row.Target)).ToArray(), Registry = Value("registry"), Repository = Value("repository"), Tag = Value("tag"), BaseImage = Value("baseImage"),
            OnecVersion = Value("onecVersion"), EdtVersion = Value("edtVersion"), RunnerVersion = Value("runnerVersion"), SeedMode = Value("seed"),
            Packages = Value("packages").Split(' ', StringSplitOptions.RemoveEmptyEntries), PlatformDistribution = Value("distributions.platform"),
            EdtDistribution = Value("distributions.edt"), RunnerDistribution = Value("distributions.runner"), SeedPath = Value("distributions.seed"),
            Context = context, NoCache = NoCache, PullBase = PullBase, ApplyAfterBuild = ApplyAfterBuild };
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class DockerContextInputRow(JsonObject original, Func<bool> canEdit, Func<string, string> safeValue, Action changed) : INotifyPropertyChanged
{
    internal JsonObject Node { get; } = (JsonObject)original.DeepClone();
    public string Source { get { var value = Node["source"]?.GetValue<string>() ?? ""; return safeValue(value) == value ? value : "[скрыто]"; } }
    public string Target
    {
        get { var value = Node["target"]?.GetValue<string>() ?? ""; return safeValue(value) == value ? value : "[скрыто]"; }
        set { if (!canEdit() || safeValue(value) != value) return; Node["target"] = value; changed(); PropertyChanged?.Invoke(this, new(nameof(Target))); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
