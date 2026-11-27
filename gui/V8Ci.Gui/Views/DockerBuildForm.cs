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
    public bool IsPath => key.StartsWith("distributions.", StringComparison.Ordinal) || key is "components.designerPath" or "dockerfilePath" or "dockerignorePath" or "contextPath" or "buildEnvPath" or "script.path" or "script.cwd" or "script.executable" or "script.repository";
    public string Value
    {
        get { JsonNode? node = settings.Read(); foreach (var part in key.Split('.')) node = node?[part]; var value = node?.GetValue<string>() ?? defaultValue; if (key == "baseImage" && value == "ubuntu:22.04") value = DockerBuildSettings.DefaultBaseImage; return safeValue(value) == value ? value : "[скрыто]"; }
        set { if (!canEdit() || safeValue(value) != value) return; settings.Set(key, value); PropertyChanged?.Invoke(this, new(nameof(Value))); changed(); }
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}
public sealed class DockerBuildForm(ImageSettings settings, Func<bool> canEdit, Func<string, string> safeValue, Action changed, Func<bool>? requiresEdt = null) : INotifyPropertyChanged
{
    public bool RequiresEdt { get { try { return requiresEdt?.Invoke() ?? true; } catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or ArgumentException or IOException) { return true; } } }
    public string SourceSummary
    {
        get { try { return (requiresEdt?.Invoke() ?? true) ? "Состав образа: платформа 1С, EDT и v8-runner" : "Состав образа: платформа 1С и v8-runner; EDT не требуется"; }
            catch (Exception error) when (error is InvalidOperationException or KeyNotFoundException or ArgumentException or IOException) { return "Проверьте формат и source-set проекта runner."; } }
    }
    public void RefreshSourceRequirements()
    {
        foreach (var name in new[] { nameof(RequiresEdt), nameof(SourceSummary), nameof(ComponentFields), nameof(PrimaryVersions), nameof(Inputs) })
            PropertyChanged?.Invoke(this, new(name));
    }
    private DockerBuildField Field(string key, string label, string defaultValue, string tooltip) => new(key, label, defaultValue, tooltip, settings, canEdit, safeValue, changed);
    private IReadOnlyList<DockerBuildField>? componentFields, componentSeedFields;
    public IReadOnlyList<DockerBuildField> ComponentFields => AllComponentFields.Where(item => RequiresEdt || item.Key is not ("components.edtImage" or "components.edtVersion")).ToArray();
    private IReadOnlyList<DockerBuildField> AllComponentFields => componentFields ??=
    [Field("components.platformImage", "Образ платформы 1С", "", "Полная ссылка на готовый Linux-образ платформы."),
     Field("components.edtImage", "Образ EDT", "", "Полная ссылка на готовый Linux-образ EDT."),
     Field("components.onecVersion", "Версия платформы", "", "Должна соответствовать выбранному образу и платформе для выгрузки базы."),
     Field("components.edtVersion", "Версия EDT", "", "Версия внутри выбранного образа EDT.")];
    public IReadOnlyList<DockerBuildField> ComponentSeedFields => componentSeedFields ??=
    [Field("distributions.seed", "Исходная база", "", "Каталог файловой ИБ либо готовый файл 1Cv8.1CD или .dt."),
     Field("components.designerPath", "Платформа для выгрузки .dt", "", "Путь к Windows 1cv8.exe. Если пусто, платформа нужной версии будет найдена автоматически.")];
    public IEnumerable<DockerBuildField> ComponentRunnerFields => ScriptFields.Where(item => item.Key is "script.runnerRepository" or "script.runnerRevision");
    public IEnumerable<DockerBuildField> ComponentIdentity => Identity.Where(item => item.Key != "baseImage");
    public string SeedMode { get => Versions.Single(item => item.Key == "seed").Value; set { Versions.Single(item => item.Key == "seed").Value = value; PropertyChanged?.Invoke(this, new(nameof(SeedMode))); } }
    private IReadOnlyList<DockerBuildField>? identity, versions, inputs, recipePaths;
    private ObservableCollection<DockerContextInputRow>? customInputs;
    private DockerBuildField? contextPath;
    public DockerBuildField ContextPath => contextPath ??= Field("contextPath", "Каталог контекста", ".v8-ci/docker/context", "Для каждой сборки создаётся отдельный подкаталог. Исходные файлы сохраняются.");
    public IReadOnlyList<DockerBuildField> Identity => identity ??= [Field("registry", "Registry / namespace", "", "Например registry.gitflic.ru/project/rt-vt/onec-images"), Field("repository", "Repository", "", "Имя итогового CI-образа."), Field("tag", "Tag", "latest", "Тег образа, до 128 символов."), Field("baseImage", "Базовый Linux-образ", DockerBuildSettings.DefaultBaseImage, "Шаблон: Astra Linux UBI18, версия закреплена digest. Для другой базы выберите собственный Dockerfile." )];
    public IReadOnlyList<DockerBuildField> Versions => versions ??= [Field("onecVersion", "Версия 1С", "8.5.1.1522", "Версия выбранного дистрибутива Linux x64, например 8.3.27.1859."), Field("edtVersion", "Версия EDT", "2026.1.2", "Версия выбранного offline дистрибутива Linux x64."), Field("runnerVersion", "Версия v8-runner", "0.11.2", "Версия выбранного готового Linux x64 binary."), Field("seed", "Seed: file / server", "file", "file — 1Cv8.1CD; server — готовый .dt."), Field("packages", "Дополнительные пакеты", "", "Через пробел: curl, git, postgresql-client, unzip.")];
    public IEnumerable<DockerBuildField> PrimaryVersions => Versions.Where(item => item.Key != "packages" && (RequiresEdt || item.Key != "edtVersion"));
    public IEnumerable<DockerBuildField> Extras => Identity.Concat(Versions.Where(item => item.Key == "packages"));
    public IReadOnlyList<DockerBuildField> Inputs => AllInputs.Where(item => RequiresEdt || item.Key != "distributions.edt").ToArray();
    private IReadOnlyList<DockerBuildField> AllInputs => inputs ??= [Field("distributions.platform", "Дистрибутив 1С", "", "Локальный .run или ZIP с Linux-установщиком .run для x64."), Field("distributions.edt", "Дистрибутив EDT", "", "Локальный offline .tar.gz для Linux x64."), Field("distributions.runner", "v8-runner для Linux", "", "Готовый binary v8-runner."), Field("distributions.seed", "Seed-база", "", "1Cv8.1CD или .dt; каталог базы не копируется целиком.")];
    public IReadOnlyList<DockerBuildField> RecipePaths => recipePaths ??= [Field("dockerfilePath", "Dockerfile", ".v8-ci/docker/Dockerfile", "Явно выбранный Dockerfile, в том числе из другого репозитория."), Field("dockerignorePath", ".dockerignore", "", "Необязательно; правило применяется к подготовленному списку файлов.")];
    private IReadOnlyList<DockerBuildField>? scriptFields;
    public IReadOnlyList<DockerBuildField> ScriptFields => scriptFields ??=
        [Field("script.repository","Каталог onec-images","","Поддерживаемая версия: " + OnecImagesRecipe.SupportedRevision),
         Field("script.projectName","Имя проекта для сборки","","Буквы, цифры, точка, дефис и подчёркивание."),
         Field("script.runnerRevision","Revision v8-runner","develop","Git revision для сборки Linux runner."),
         Field("script.runnerRepository","Репозиторий v8-runner","https://github.com/Kyrales/v8-runner-rust.git","HTTPS URL без учётных данных."),
         Field("script.path","Внешний скрипт","","Выбранный скрипт выполняется только после просмотра и подтверждения доверия."),
         Field("buildEnvPath","Файл параметров сборки","","Разбирается как данные; исходный файл не передаётся в source/eval."),
         Field("script.executable","Исполняемый файл","","По умолчанию PowerShell 7. Для произвольного скрипта можно выбрать Bash или другой интерпретатор."),
         Field("script.cwd","Рабочий каталог","","Необязательно: по умолчанию каталог скрипта.")];
    public IEnumerable<DockerBuildField> ControlledScriptFields => ScriptFields.Take(4);
    public IEnumerable<DockerBuildField> LegacyScriptFields => ScriptFields.Skip(4);
    public IEnumerable<DockerBuildField> ScriptVersions => Versions.Where(item=>item.Key is "onecVersion" or "edtVersion" or "seed");
    public IEnumerable<DockerBuildField> ScriptSeed => Inputs.Where(item=>item.Key=="distributions.seed");
    private ObservableCollection<DockerScriptArgumentRow>? scriptArguments;
    public ObservableCollection<DockerScriptArgumentRow> ScriptArguments
    {
        get
        {
            if(scriptArguments is not null)return scriptArguments;
            scriptArguments=[];
            if(settings.Read()["script"]?["arguments"] is JsonArray arguments)
            {
                if(arguments.Count>256)throw new InvalidOperationException("Слишком много аргументов скрипта.");
                foreach(var argument in arguments)scriptArguments.Add(new(argument?.GetValue<string>()??"",canEdit,safeValue,SaveScriptArguments));
            }
            return scriptArguments;
        }
    }
    public void AddScriptArgument(){if(!canEdit() || ScriptArguments.Count>=256)return;ScriptArguments.Add(new("",canEdit,safeValue,SaveScriptArguments));SaveScriptArguments();}
    public void RemoveScriptArgument(DockerScriptArgumentRow row){if(!canEdit())return;ScriptArguments.Remove(row);SaveScriptArguments();}
    private void SaveScriptArguments(){settings.SetScriptArguments(ScriptArguments.Select(row=>row.ReadForOperation()));changed();}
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
    public bool RebuildOnecPlatform { get => Bool("script.rebuildPlatform"); set => SetBool("script.rebuildPlatform", value); }
    public bool RebuildEdt { get => Bool("script.rebuildEdt"); set => SetBool("script.rebuildEdt", value); }
    public bool PullBase { get => Bool("pullBase"); set => SetBool("pullBase", value); }
    public bool ApplyAfterBuild { get => Bool("applyAfterBuild"); set => SetBool("applyAfterBuild", value); }
    private bool Bool(string key) { JsonNode? node=settings.Read(); foreach(var part in key.Split('.')) node=node?[part]; return node?.GetValue<bool>() ?? false; }
    private void SetBool(string key, bool value, [CallerMemberName] string? property = null) { if (!canEdit()) return; settings.Set(key, value); PropertyChanged?.Invoke(this, new(property)); changed(); }
    public DockerBuildSettings Snapshot(string context, string method = "generated", bool resolveSources = true)
    {
        var includeEdt = resolveSources && (method is "components" or "generated") ? requiresEdt?.Invoke() ?? true : true;
        string Value(string key) => Identity.Concat(Versions).Concat(AllInputs).Single(field => field.Key == key).Value;
        return new() { RequiresEdt = includeEdt, Method = method, DockerfilePath = RecipePaths[0].Value, DockerignorePath = RecipePaths[1].Value, ContextDirectory = ContextPath.Value,
            ContextInputs = CustomInputs.Select(row => new DockerContextInput(row.Source, row.Target)).ToArray(), Registry = Value("registry"), Repository = Value("repository"), Tag = Value("tag"), BaseImage = Value("baseImage"),
            OnecVersion = method == "components" ? AllComponentFields.Single(field => field.Key == "components.onecVersion").Value : Value("onecVersion"),
            EdtVersion = !includeEdt ? "" : method == "components" ? AllComponentFields.Single(field => field.Key == "components.edtVersion").Value : Value("edtVersion"), RunnerVersion = Value("runnerVersion"), SeedMode = Value("seed"),
            ComponentPlatformImage = AllComponentFields.Single(field => field.Key == "components.platformImage").Value,
            ComponentEdtImage = includeEdt ? AllComponentFields.Single(field => field.Key == "components.edtImage").Value : "",
            DesignerPath = ComponentSeedFields.Single(field => field.Key == "components.designerPath").Value,
            Packages = Value("packages").Split(' ', StringSplitOptions.RemoveEmptyEntries), PlatformDistribution = Value("distributions.platform"),
            EdtDistribution = includeEdt ? Value("distributions.edt") : "", RunnerDistribution = Value("distributions.runner"), SeedPath = Value("distributions.seed"),
            Context = context, NoCache = NoCache, RebuildOnecPlatform = RebuildOnecPlatform, RebuildEdt = RebuildEdt, PullBase = PullBase, ApplyAfterBuild = ApplyAfterBuild,
            OnecImagesDirectory = ScriptFields.Single(field=>field.Key=="script.repository").Value, ProjectName = ScriptFields.Single(field=>field.Key=="script.projectName").Value,
            RunnerRevision = ScriptFields.Single(field=>field.Key=="script.runnerRevision").Value, RunnerRepository = ScriptFields.Single(field=>field.Key=="script.runnerRepository").Value,
            ScriptPath = ScriptFields.Single(field=>field.Key=="script.path").Value, BuildEnvironmentPath = ScriptFields.Single(field=>field.Key=="buildEnvPath").Value,
            ScriptExecutable = ScriptFields.Single(field=>field.Key=="script.executable").Value, ScriptWorkingDirectory = ScriptFields.Single(field=>field.Key=="script.cwd").Value,
            ScriptArguments=ScriptArguments.Select(row=>row.ReadForOperation()).ToArray() };
    }
    public event PropertyChangedEventHandler? PropertyChanged;
}

public sealed class DockerScriptArgumentRow(string initial,Func<bool> canEdit,Func<string,string> safeValue,Action changed):INotifyPropertyChanged
{
    private string value=initial;
    internal string ReadForOperation()=>safeValue(value)==value ? value : throw new InvalidOperationException("Уберите закрытое значение из аргументов скрипта.");
    public string Value {get=>safeValue(value)==value ? value : "[скрыто]";set {if(!canEdit() || value.Contains('\0') || safeValue(value)!=value)return;this.value=value;PropertyChanged?.Invoke(this,new(nameof(Value)));changed();}}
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
