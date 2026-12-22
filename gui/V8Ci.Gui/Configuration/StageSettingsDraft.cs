using System.Globalization;
using System.IO;
using System.Text.Json.Nodes;
using V8Ci.Gui.Security;

namespace V8Ci.Gui.Configuration;

internal enum StageInput { Text, File, Variable, VariableFile, Secret, TokenName, Flag, Modes, Choice, Milliseconds, Seconds, Minutes, Retention }

internal sealed class StageField(string path, string group, string key, string label, StageInput input,
    string initial, bool required, string[] options, string? hint)
{
    internal string Path => path;
    internal string Group => group;
    internal string Key => key;
    internal string Label => label;
    internal StageInput Input => input;
    internal string[] Options => options;
    internal string? Hint => hint;
    internal string Text { get; set; } = initial;
    internal string? SuggestedText { get; set; }
    internal bool HasLocalValue { get; init; }
    internal bool IsSuggested => SuggestedText is not null && Text == SuggestedText;
    private string Initial { get; } = initial;
    internal bool Changed => Text != Initial;
    internal void Reset() => Text = Initial;
    internal bool Required => required;
    internal string? Variable => Input switch
    {
        StageInput.TokenName => Text,
        StageInput.Variable or StageInput.VariableFile or StageInput.Secret => ProjectFieldBinding.Reference(Text),
        _ => null
    };

    internal JsonNode? Parse()
    {
        var value = Text.Trim();
        if (value.Length == 0 && !required) return null;
        if (value.Length == 0) throw new InvalidOperationException($"Заполните поле «{Label}».");
        switch (Input)
        {
            case StageInput.Flag: return JsonValue.Create(bool.Parse(value));
            case StageInput.Choice when !Options.Contains(value):
                throw new InvalidOperationException($"Выберите значение поля «{Label}».");
            case StageInput.Modes:
                var modes = value.Split(',');
                if (modes.Except(Options).Any()) throw new InvalidOperationException("Проверьте список режимов синтаксиса.");
                if (!modes.Contains("extended-modules-check") && modes.Any(x => x is "check-use-synchronous-calls" or "check-use-modality"))
                    throw new InvalidOperationException("Для проверки синхронных вызовов и модальности включите расширенную проверку модулей.");
                return new JsonArray(modes.Select(x => (JsonNode?)JsonValue.Create(x)).ToArray());
            case StageInput.Milliseconds:
            case StageInput.Retention:
                if (!long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var n) || n <= 0 ||
                    Input == StageInput.Retention && n > 100)
                    throw new InvalidOperationException(Input == StageInput.Retention
                        ? "Укажите от 1 до 100 снимков." : "Общий таймаут должен быть целым числом больше нуля.");
                return JsonValue.Create(n);
            case StageInput.Seconds:
            case StageInput.Minutes:
                if (long.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out _))
                    value += Input == StageInput.Minutes ? "m" : "s";
                if (DurationMs(value) is not > 0) throw new InvalidOperationException($"Укажите положительный таймаут в поле «{Label}».");
                break;
            case StageInput.Secret when Variable is null:
                throw new InvalidOperationException($"Для поля «{Label}» выберите переменную окружения.");
            case StageInput.TokenName when !EnvDocument.ValidName(value):
                throw new InvalidOperationException("Укажите имя переменной токена без скобок и знака $.");
            case StageInput.File when value.Contains("${"):
                throw new InvalidOperationException($"Поле «{Label}» требует путь к файлу без переменных.");
        }
        if (Key.EndsWith("_url", StringComparison.Ordinal) && !value.Contains("${", StringComparison.Ordinal))
            ValidateUrl(value);
        return JsonValue.Create(value);
    }

    internal void ValidateUrl(string value)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri) || uri.Scheme is not ("http" or "https")
            || uri.Host.Length == 0 || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0)
            throw new InvalidOperationException($"В поле «{Label}» нужен адрес HTTP или HTTPS без логина, пароля и параметров запроса.");
    }

    internal static long? DurationMs(string text)
    {
        var unit = text.EndsWith("ms", StringComparison.Ordinal) ? "ms" : text.Length == 0 ? "" : text[^1..];
        var factor = unit switch { "ms" => 1, "s" => 1000, "m" => 60000, "h" => 3600000, _ => 0 };
        return factor > 0 && long.TryParse(text[..^unit.Length], NumberStyles.None, CultureInfo.InvariantCulture, out var n)
            && n <= long.MaxValue / factor ? n * factor : null;
    }
}

internal sealed class StageSettingsDraft
{
    private const string AllureGroup = "report.publish.allure";
    private readonly DocumentSet documents;
    private readonly EnvironmentWorkspace? environment;
    private readonly ProjectFieldBinding? bindings;
    private readonly bool newAllureSettings;
    private readonly Dictionary<string, string> originals;
    private readonly Dictionary<string, string> pending = new(StringComparer.OrdinalIgnoreCase);
    internal List<StageField> Fields { get; } = [];
    internal string Title { get; }
    internal bool CanEditVariables => environment is not null;
    internal bool IsAllure => Fields.Any(f => f.Key == AllureGroup + ".service_url");
    internal bool AllureAuthEnabled => AllureField("auth.enabled").Text == "true";
    private StageField AllureField(string key) => Fields.Single(f => f.Key == AllureGroup + "." + key);
    internal static bool IsAllureCredential(StageField field) =>
        field.Key is AllureGroup + ".auth.username" or AllureGroup + ".auth.password";
    internal static bool Supports(string kind) => kind is "v8.prepare" or "v8.syntax" or "v8.test.yaxunit" or "v8.test.va"
        or "sonar.scan" or "report.publish" or "release.publish" or "notify.send";

    internal StageSettingsDraft(DocumentSet documents, EnvironmentWorkspace? environment, string kind)
    {
        this.documents = documents;
        this.environment = environment;
        bindings = environment is null ? null : new ProjectFieldBinding(documents, environment);
        originals = documents.Documents.Where(d => d.IsEnvironment || d.Role is DocumentRole.Orchestrator or DocumentRole.Runner or DocumentRole.RunnerLocal)
            .ToDictionary(d => d.Path, d => d.Draft, StringComparer.OrdinalIgnoreCase);
        var main = new ConfigurationForm(documents, documents.ConfigurationPath, "orchestrator");
        ConfigurationForm source = main;
        ConfigurationForm? local = null;
        var group = "";
        void Add(string name, string label, StageInput input, string fallback = "", bool required = false,
            string[]? options = null, string? hint = null)
        {
            var key = name.Length == 0 ? group : group + "." + name;
            var keys = key.Split('.');
            // A local leaf overrides the primary file even when it explicitly contains null.
            var overridden = local?.ReadValue(keys[..^1]) is JsonObject parent && parent.ContainsKey(keys[^1]);
            var raw = source.ReadValue(keys);
            var path = source.Document.Path;
            var text = raw is JsonArray array ? string.Join(",", array.Select(item => item?.ToString())) : raw?.ToString() ?? fallback;
            if (input == StageInput.Flag) text = text.ToLowerInvariant();
            if (input is StageInput.Seconds or StageInput.Minutes && StageField.DurationMs(text) is long ms)
            {
                var unit = input == StageInput.Minutes ? 60000 : 1000;
                if (ms % unit == 0) text = (ms / unit).ToString(CultureInfo.InvariantCulture);
            }
            var savedDefault = raw is null && (input == StageInput.Modes || required && name == "request_timeout" && group == AllureGroup && newAllureSettings);
            if (overridden)
                hint = (hint is null ? "" : hint + "\n") +
                    "При локальном запуске значение перекрывается файлом " + Path.GetFileName(local!.Document.Path) +
                    ". Он не передаётся по SSH. Локальное переопределение можно изменить вручную в файлах настроек.";
            var field = new StageField(path, group, key, label, input,
                savedDefault ? "" : text, required, options ?? [], hint)
            {
                Text = text,
                HasLocalValue = overridden && !string.IsNullOrWhiteSpace(local!.ReadValue(keys)?.ToString())
            };
            if (string.IsNullOrWhiteSpace(raw?.ToString()) && (input is StageInput.File or StageInput.VariableFile))
                field.Text = PathEditor.ExistingStandardFile(key, path) ?? text;
            if (environment is not null && string.IsNullOrWhiteSpace(text) && AllureVariable(key) is { } variable &&
                (input == StageInput.Secret || !IsPrivate(variable)))
                field.Text = "${" + variable + "}";
            if (field.Changed) field.SuggestedText = field.Text;
            Fields.Add(field);
        }
        void Publication()
        {
            Add("publish_mode", "Режим публикации", StageInput.Choice, "disabled", options: ["disabled", "dry-run", "live"]);
            Add("request_timeout", "Таймаут запроса, с", StageInput.Seconds, "30", true);
        }
        switch (kind)
        {
            case "v8.test.va":
            case "v8.test.yaxunit":
                var va = kind == "v8.test.va";
                Title = va ? "Vanessa Automation" : "YAxUnit";
                group = va ? "tests.va" : "tests.yaxunit";
                var reference = documents.ReadYamlScalar(documents.ConfigurationPath, ["project"]) ?? "v8project.yaml";
                if (reference.Contains("${", StringComparison.Ordinal))
                    throw new InvalidOperationException("Укажите путь к файлу настроек проекта в поле project.");
                var canonical = DocumentPaths.Canonical(Path.GetFullPath(reference, documents.ConfigurationRoot));
                var primary = documents.Documents.FirstOrDefault(d => d.Role == DocumentRole.Runner &&
                    d.Path.Equals(canonical, StringComparison.OrdinalIgnoreCase));
                if (primary is null)
                    throw new InvalidOperationException("Не удалось открыть файл настроек проекта. Проверьте путь project в файлах настроек.");
                source = new ConfigurationForm(documents, primary.Path, "runner");
                var localPath = DocumentPaths.Canonical(Path.Combine(Path.GetDirectoryName(primary.Path)!, "v8project.local.yaml"));
                if (documents.Documents.Any(d => d.Role == DocumentRole.RunnerLocal && d.Path.Equals(localPath, StringComparison.OrdinalIgnoreCase)))
                    local = new ConfigurationForm(documents, localPath, "runner-local");
                if (va)
                {
                    Add("params_path", "Файл параметров JSON", StageInput.File, required: true);
                    Add("fail_fast", "Остановить после первой ошибки", StageInput.Flag, "false");
                }
                string[] seconds = ["tests", "execution_timeout_seconds"];
                var inherited = local?.ReadValue(seconds) ?? source.ReadValue(seconds);
                var fallback = long.TryParse(inherited?.ToString(), out var s) && s is > 0 and <= 86400 ? s * 1000 : 300000;
                var reset = fallback.ToString(CultureInfo.InvariantCulture);
                var inheritedFrom = inherited is null ? "значение по умолчанию" : "tests.execution_timeout_seconds";
                Add("timeouts.total_ms", "Общий таймаут, мс", StageInput.Milliseconds,
                    hint: $"Если поле пустое, действует {reset} мс ({inheritedFrom}). Таймаут этапа может завершить запуск раньше.");
                if (va)
                {
                    group = "tools.va.epf_path";
                    Add("", "Путь к обработке Vanessa", StageInput.File, required: true);
                }
                break;
            case "v8.prepare":
                Title = "Миграция базы";
                group = "prepare.migration";
                Add("close_epf", "Обработка завершения обновления", StageInput.VariableFile);
                Add("timeout", "Таймаут ожидания, мин", StageInput.Minutes, "20");
                Add("use_hw_licenses", "Отключить аппаратные лицензии", StageInput.Flag, "false");
                break;
            case "v8.syntax":
                Title = "Синтаксическая проверка";
                group = "syntax";
                Add("exception_file", "Файл исключений", StageInput.File);
                Add("modes", "Режимы проверки", StageInput.Modes,
                    "thin-client,server,unreference-procedures,handlers-existence,empty-handlers,extended-modules-check", true,
                    FieldCatalog.All.Single(f => f.Document == "orchestrator" && f.JsonPath == "syntax.modes.*").Options.ToArray());
                break;
            case "sonar.scan":
                Title = "SonarQube";
                group = "sonar";
                Add("server_url", "Адрес сервера", StageInput.Variable, required: true);
                Add("token_env", "Имя переменной с токеном", StageInput.TokenName, "SONAR_TOKEN");
                Add("properties_file", "Файл настроек", StageInput.File);
                Add("scanner.image", "Образ сканера", StageInput.Variable, required: true);
                Add("scanner.transport", "Передача файлов", StageInput.Choice, "auto", options: ["auto", "mount", "copy"]);
                break;
            case "report.publish":
                Title = "Публикация в Allure Docker Service";
                group = AllureGroup;
                newAllureSettings = main.ReadValue(["report", "publish", "allure"]) is null;
                Add("service_url", "Адрес сервиса", StageInput.Variable, required: true,
                    hint: "HTTP передаёт данные открытым текстом.");
                Add("request_timeout", "Таймаут публикации, с", StageInput.Seconds, newAllureSettings ? "300" : "30", true,
                    hint: "Общее время на вход, ожидание блокировки и публикацию. Увеличьте лимит при большом числе вложений.");
                Add("auth.enabled", "Включена авторизация", StageInput.Flag, "false",
                    hint: "Для публикации нужен Admin. Задайте SECURITY_ENABLED=1, SECURITY_USER=admin и SECURITY_PASS=ваш_пароль, затем пересоздайте контейнер.");
                Add("auth.username", "Логин", StageInput.Variable);
                Add("auth.password", "Пароль", StageInput.Secret);
                break;
            case "release.publish":
                var flic = main.ReadValue(["release", "publish", "gitflic"]) is not null;
                if (flic && main.ReadValue(["release", "publish", "gitlab"]) is not null)
                    throw new InvalidOperationException("В release.publish оставьте только одного поставщика публикации.");
                group = flic ? "release.publish.gitflic" : "release.publish.gitlab";
                var service = flic ? "GitFlic" : "GitLab";
                Title = "Публикация в " + service;
                Publication();
                Add("api_url", "Адрес API " + service, StageInput.Variable, required: true);
                Add("project", "Проект", StageInput.Variable, required: true);
                Add("token", "Токен API", StageInput.Secret, required: true);
                Add("registry_token", "Токен реестра", StageInput.Secret, hint: "Если не задан, используется токен API.");
                Add("connect_timeout", "Таймаут подключения, с", StageInput.Seconds, "10", true);
                Add("snapshot_retention", "Количество сохраняемых снимков", StageInput.Retention, "5");
                break;
            case "notify.send":
                Title = "Уведомления в Telegram";
                group = "notify.send";
                Add("title", "Заголовок", StageInput.Text, "v8-ci");
                group = "notify.send.telegram";
                Publication();
                Add("api_url", "Адрес API Telegram", StageInput.Variable, "https://api.telegram.org", true);
                Add("chat_id", "Идентификатор чата", StageInput.Variable, required: true);
                Add("token", "Токен бота", StageInput.Secret, required: true);
                break;
            default: throw new ArgumentOutOfRangeException(nameof(kind));
        }
    }

    private bool IsPrivate(string name) => bindings?.IsSecretVariable(name) == true ||
        name.Contains("TOKEN", StringComparison.OrdinalIgnoreCase) || name.Contains("PASSWORD", StringComparison.OrdinalIgnoreCase) ||
        name.Contains("SECRET", StringComparison.OrdinalIgnoreCase) ||
        Fields.Any(field => field.Input is StageInput.Secret or StageInput.TokenName &&
            string.Equals(field.Variable, name, StringComparison.OrdinalIgnoreCase));

    internal IEnumerable<string> Variables(StageField field)
    {
        var names = Fields.Select(f => f.Variable).OfType<string>();
        if (environment is not null)
            names = names.Concat(environment.Current.Entries.Select(e => e.Name)).Concat(environment.DeclaredNames);
        if (bindings is not null) names = names.Concat(bindings.ReferencedVariables);
        var suggested = field.Key switch
        {
            "sonar.server_url" => new[] { "SONAR_HOST_URL" },
            "sonar.token_env" => ["SONAR_TOKEN"],
            "sonar.scanner.image" => ["SONAR_SCANNER_IMAGE"],
            "release.publish.gitlab.api_url" => ["CI_API_V4_URL"],
            "release.publish.gitlab.project" => ["CI_PROJECT_PATH"],
            "release.publish.gitlab.token" => ["GITLAB_API_TOKEN"],
            "release.publish.gitlab.registry_token" => ["CI_JOB_TOKEN"],
            "release.publish.gitflic.token" => ["V8_CI_GITFLIC_TOKEN"],
            "notify.send.telegram.chat_id" => ["TELEGRAM_CHAT_ID"],
            "notify.send.telegram.token" => ["TELEGRAM_BOT_TOKEN"],
            _ => AllureVariable(field.Key) is { } variable ? [variable] : Array.Empty<string>()
        };
        var secret = field.Input is StageInput.Secret or StageInput.TokenName;
        return suggested.Where(name => secret || !IsPrivate(name))
            .Concat(names.Where(name => !EnvironmentWorkspace.IsLegacyAllureLock(name) && IsPrivate(name) == secret).Order(StringComparer.OrdinalIgnoreCase))
            .Distinct(StringComparer.OrdinalIgnoreCase);
    }

    private static string? AllureVariable(string key) => key switch
    {
        "report.publish.allure.service_url" => "ALLURE_SERVICE_URL",
        "report.publish.allure.auth.username" => "ALLURE_USERNAME",
        "report.publish.allure.auth.password" => "ALLURE_PASSWORD",
        _ => null
    };

    private string? ConfiguredValue(string name) => environment?.ReadValue(name) ?? Environment.GetEnvironmentVariable(name);

    internal bool ShowsSuggestedValue(StageField field) => field.Variable is null && field.IsSuggested;

    internal string Value(StageField field)
    {
        if (field.Variable is not { } name) return field.Input == StageInput.Secret ? "" : field.Text;
        if (field.Input != StageInput.Secret && IsPrivate(name)) return "";
        return pending.GetValueOrDefault(name) ?? ConfiguredValue(name) ?? "";
    }

    internal void EditVariable(StageField field, string value)
    {
        var name = field.Variable ?? throw new InvalidOperationException("Сначала выберите переменную.");
        if (value == (ConfiguredValue(name) ?? "")) pending.Remove(name);
        else pending[name] = value;
    }

    internal void Bind(StageField field, string? name)
    {
        if (name is null && field.Input == StageInput.Secret && IsAllureCredential(field))
            throw new InvalidOperationException("Для пароля Allure выберите переменную окружения.");
        if (name is not null && !EnvDocument.ValidName(name)) throw new ArgumentException("Некорректное имя переменной.");
        if (name is not null && field.Input is not (StageInput.Secret or StageInput.TokenName) && IsPrivate(name))
            throw new InvalidOperationException("Секретную переменную нельзя выбрать для открытого поля.");
        var previous = field.Variable;
        field.Text = name is null ? field.Input == StageInput.Secret ? "" : Value(field)
            : field.Input == StageInput.TokenName ? name : "${" + name + "}";
        if (previous is not null && !Fields.Any(f => string.Equals(f.Variable, previous, StringComparison.OrdinalIgnoreCase)))
            pending.Remove(previous);
    }

    private void ValidateAllureCredentials()
    {
        foreach (var field in Fields.Where(IsAllureCredential))
            if (field.Input == StageInput.Secret && field.Variable is null || string.IsNullOrWhiteSpace(Value(field)))
                throw new InvalidOperationException(field.Input == StageInput.Secret
                    ? $"Заполните поле «{field.Label}» и выберите переменную окружения."
                    : $"Заполните поле «{field.Label}».");
    }

    internal Task<(bool Success, string Message)> CheckAllureAsync(string executable, CancellationToken ct)
    {
        var endpoint = AllureField("service_url");
        var url = Value(endpoint);
        endpoint.ValidateUrl(url);
        if (AllureAuthEnabled) ValidateAllureCredentials();
        return Execution.AllureProbe.CheckAsync(documents.Project, executable, url,
            AllureAuthEnabled ? Value(AllureField("auth.username")) : null,
            AllureAuthEnabled ? Value(AllureField("auth.password")) : null, ct);
    }

    internal void Save()
    {
        if (IsAllure && AllureAuthEnabled) ValidateAllureCredentials();
        var variables = new Dictionary<string, string>(pending, StringComparer.OrdinalIgnoreCase);
        var hasCredentialDraft = Fields.Where(IsAllureCredential).Any(field =>
            field.Changed && !field.IsSuggested || field.Variable is { } name && variables.ContainsKey(name));
        var keepAllureIncomplete = false;
        if (newAllureSettings)
        {
            var missing = Fields.FirstOrDefault(field => field.Input == StageInput.Variable && field.Required &&
                string.IsNullOrWhiteSpace(Value(field)));
            if (missing is not null)
            {
                if (hasCredentialDraft || Fields.Any(field => field.Changed && !field.IsSuggested))
                    throw new InvalidOperationException($"Для сохранения настроек Allure заполните поле «{missing.Label}».");
                keepAllureIncomplete = true;
                if (variables.Count == 0) return;
            }
        }
        if (Fields[0].Input == StageInput.VariableFile && string.IsNullOrWhiteSpace(Fields[0].Text))
            foreach (var option in Fields.Skip(1)) option.Reset();
        if (!Fields.Any(f => f.Changed) && variables.Count == 0) return;
        if (originals.Any(pair => documents.Get(pair.Key).Draft != pair.Value))
            throw new InvalidOperationException("Настройки изменились. Закройте окно и откройте его заново.");
        var copy = documents.StageSettingsCopy();
        IReadOnlyList<StageField> fieldsToSave = keepAllureIncomplete ? [] : Fields;
        var edits = fieldsToSave.Where(f => f.Changed).ToList();
        if (IsAllure && !AllureAuthEnabled)
        {
            var hasAuth = documents.ReadYamlScalar(documents.ConfigurationPath, ["report", "publish", "allure", "auth", "enabled"]) is not null;
            if (!hasAuth && hasCredentialDraft) edits.Add(AllureField("auth.enabled"));
            if (!hasCredentialDraft) edits.RemoveAll(f => IsAllureCredential(f) && (!hasAuth || f.IsSuggested));
        }
        foreach (var group in fieldsToSave.GroupBy(f => f.Group))
        {
            if (!group.Any(f => f.Changed)) continue;
            foreach (var field in group.Where(f => f.Required && !f.Changed && !f.HasLocalValue))
            {
                var form = new ConfigurationForm(copy, field.Path, copy.GetFormat(copy.Get(field.Path))!);
                if (form.ReadValue(field.Key.Split('.')) is null) edits.Add(field);
            }
        }
        foreach (var field in edits)
        {
            var value = field.Parse();
            if (field.Input is StageInput.Variable or StageInput.VariableFile && field.Variable is { } name && IsPrivate(name))
                throw new InvalidOperationException("Секретную переменную нельзя выбрать для открытого поля.");
            copy.SetStageValue(field.Path, field.Key.Split('.'), value);
        }
        if (variables.Count != 0)
        {
            var workspace = environment?.ForDraft(copy) ?? throw new InvalidOperationException("Не загружено окружение проекта.");
            foreach (var (name, value) in variables)
            {
                var related = Fields.Where(f => string.Equals(f.Variable, name, StringComparison.OrdinalIgnoreCase)).ToList();
                if (related.Count == 0) continue;
                if (IsPrivate(name) && related.Any(f => f.Input is StageInput.Variable or StageInput.VariableFile))
                    throw new InvalidOperationException("Секретную переменную нельзя редактировать в открытом поле.");
                foreach (var endpoint in related.Where(field => field.Key.EndsWith("_url", StringComparison.Ordinal)))
                    if (value.Length > 0) endpoint.ValidateUrl(value);
                if (related.Any(f => f.Key == AllureGroup + ".auth.password"))
                {
                    workspace.SetProtectedSecret(name, value);
                    continue;
                }
                workspace.Set(name, value.Length == 0 ? EnvValueKind.Empty :
                    IsPrivate(name) ? EnvValueKind.SecretReference : EnvValueKind.Value, value);
            }
        }
        if (newAllureSettings && !keepAllureIncomplete && edits.Count > 0)
        {
            copy.SetStageValue(copy.ConfigurationPath, ["report", "publish", "allure", "project_id"], "${ALLURE_PROJECT_ID}");
            copy.SetStageValue(copy.ConfigurationPath, ["report", "publish", "allure", "publish_mode"], JsonValue.Create("live"));
        }
        var changes = copy.Documents.Where(d => d.Draft != originals[d.Path]).ToArray();
        foreach (var change in changes)
            if (!change.IsSyntaxValid || documents.Get(change.Path).IsReadOnly)
                throw new InvalidOperationException("Проверьте файл " + Path.GetFileName(change.Path) + " в редакторе настроек.");
        var affected = variables.Keys.ToDictionary(name => name, name => bindings!.AffectedProfiles(name));
        foreach (var change in changes)
            if (change.NeedsDiffApproval) documents.ProposeRewrite(change.Path, change.Draft);
            else documents.SetDraft(change.Path, change.Draft);
        foreach (var pair in affected.Where(pair => pair.Value.Count != 0))
            environment!.TrackAffectedProfiles(pair.Key, pair.Value);
    }
}
