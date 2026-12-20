namespace V8Ci.Gui.Configuration;

internal static class OrchestratorFields
{
    public static IEnumerable<FieldDescriptor> Create()
    {
        var fields = new Dictionary<string, FieldDescriptor>(StringComparer.Ordinal);
        void Add(string path, string type, string section, string rule, params string[] options) =>
            fields[path] = new("orchestrator", path, section, type, rule, FieldCatalog.IsSecret(path)) { Options = Array.AsReadOnly(options) };
        void Texts(string prefix, string section, params string[] names)
        { foreach (var name in names) Add(prefix + name, "Text", section, "string"); }
        void Locks(string prefix, string section)
        {
            Add(prefix, "Object", section, "object");
            Add(prefix + ".mode", "Choice", section, "enum", "shared", "local");
            Add(prefix + ".root", "Path", section, "path"); Add(prefix + ".timeout", "Duration", section, "duration");
        }
        void Executor(string prefix)
        {
            Add(prefix, "Object", "Проект", "executor");
            Add(prefix + ".type", "Choice", "Проект", "enum", "local", "docker");
            Texts(prefix + ".", "Docker", "image");
            Add(prefix + ".env", "Collection", "Проект", "env-names");
            Add(prefix + ".env.*", "Text", "Проект", "env-name");
            Add(prefix + ".extra_hosts", "NamedCollection", "Docker", "string-map");
            Add(prefix + ".extra_hosts.*", "Text", "Docker", "string");
            Add(prefix + ".mounts", "Collection", "Docker", "array"); Add(prefix + ".mounts.*", "Object", "Docker", "object");
            Add(prefix + ".mounts.*.source", "Path", "Docker", "path");
            Add(prefix + ".mounts.*.target", "Text", "Docker", "absolute-container-path");
            Add(prefix + ".mounts.*.read_only", "Boolean", "Docker", "boolean");
        }
        void Infobase(string prefix)
        {
            const string section = "Базы и профили";
            Add(prefix, "Object", section, "infobase");
            Add(prefix + ".type", "Choice", section, "enum", "file", "server");
            Texts(prefix + ".", section, "user", "password", "server", "cluster_host");
            Add(prefix + ".seed", "Path", section, "seed"); Add(prefix + ".ras_port", "Number", section, "port");
            Add(prefix + ".dbms", "Object", section, "object");
            Add(prefix + ".dbms.kind", "Choice", section, "enum", "postgresql", "mssql");
            Texts(prefix + ".dbms.", section, "server", "user", "password");
            Add(prefix + ".cluster_auth", "Object", section, "object"); Texts(prefix + ".cluster_auth.", section, "user", "password");
            Add(prefix + ".databases", "Object", section, "object"); Texts(prefix + ".databases.", section, "prepare", "syntax", "yaxunit");
            Add(prefix + ".databases.va", "Text", section, "va-database-csv");
            fields[prefix + ".databases.va"] = fields[prefix + ".databases.va"] with { Tooltip = "Имена баз Vanessa через запятую в порядке этапов конвейера. Для каждого этапа нужна отдельная база. Имена должны отличаться от баз подготовки и YAxUnit." };
            Locks(prefix + ".locks", section);
        }
        Add("version", "Number", "Проект", "schema-v2");
        Add("project", "Path", "Проект", "path"); Texts("", "Проект", "default_profile", "default_pipeline");
        Executor("executor"); Infobase("infobase");
        Add("syntax", "Object", "Тесты", "object");
        Add("syntax.exception_file", "Path", "Тесты", "path");
        Add("syntax.modes", "Collection", "Тесты", "nonempty-array");
        Add("syntax.modes.*", "Choice", "Тесты", "enum", "config-log-integrity", "incorrect-references", "thin-client", "web-client", "mobile-client", "server", "external-connection", "external-connection-server", "mobile-app-client", "mobile-app-server", "thick-client-managed-application", "thick-client-server-managed-application", "thick-client-ordinary-application", "thick-client-server-ordinary-application", "mobile-client-digi-sign", "distributive-modules", "unreference-procedures", "handlers-existence", "empty-handlers", "extended-modules-check", "check-use-synchronous-calls", "check-use-modality", "unsupported-functional", "all-extensions");
        Add("scheduling", "Object", "Конвейер", "object");
        Add("scheduling.max_parallel", "Number", "Конвейер", "positive-integer");
        Add("profiles", "NamedCollection", "Базы и профили", "profiles"); Add("profiles.*", "Object", "Базы и профили", "object");
        Executor("profiles.*.executor"); Infobase("profiles.*.infobase");
        Add("prepare", "Object", "Проект", "object"); Add("prepare.migration", "Object", "Проект", "object");
        Add("prepare.migration.close_epf", "Path", "Проект", "path"); Add("prepare.migration.timeout", "Duration", "Проект", "duration");
        Add("prepare.migration.use_hw_licenses", "Boolean", "Проект", "boolean");
        Add("prepare.after", "Collection", "Проект", "array"); Add("prepare.after.*", "Object", "Проект", "exec");
        Add("pipelines", "NamedCollection", "Конвейер", "pipelines"); Add("pipelines.*", "Collection", "Конвейер", "steps");
        Add("pipelines.*.*", "Step", "Конвейер", "step", PipelineEditor.Kinds.ToArray());
        foreach (var prefix in new[] { "prepare.after.*", "pipelines.*.*" })
        {
            var section = prefix.StartsWith("prepare", StringComparison.Ordinal) ? "Проект" : "Конвейер";
            Texts(prefix + ".", section, "command"); Add(prefix + ".cwd", "Path", section, "path");
            Add(prefix + ".args", "Collection", section, "strings"); Add(prefix + ".env", "Collection", section, "env-names");
            Add(prefix + ".args.*", "Text", section, "string"); Add(prefix + ".env.*", "Text", section, "env-name");
            Add(prefix + ".timeout", "Duration", section, "duration");
        }
        foreach (var name in new[] { "tag", "untag" })
        {
            var path = "pipelines.*.*." + name;
            Add(path, "Text", "Конвейер", "va-tag-csv");
            fields[path] = fields[path] with { Tooltip = "Теги фича-файлов через запятую. При совпадении tag имеет приоритет над untag. Пустая строка сохраняет фильтры профиля." };
        }
        Add("pipelines.*.*.step", "Choice", "Конвейер", "step-name", PipelineEditor.Kinds.ToArray()); Add("pipelines.*.*.retry", "Number", "Конвейер", "test-retry");
        Add("pipelines.*.*.needs", "Collection", "Конвейер", "strings");
        Add("pipelines.*.*.needs.*", "Text", "Конвейер", "string");
        Add("pipelines.*.*.extensions", "Collection", "Конвейер", "strings");
        Add("pipelines.*.*.extensions.*", "Text", "Конвейер", "string");
        fields["pipelines.*.*.extensions"] = fields["pipelines.*.*.extensions"] with { Tooltip = "Точные имена из source-set. Без списка собираются все расширения проекта." };
        foreach (var prefix in new[] { "report", "report.publish", "release", "release.publish", "notify", "notify.send" }) Add(prefix, "Object", "Интеграции", "object");
        foreach (var prefix in new[] { "report.publish.allure", "release.publish.gitflic", "release.publish.gitlab", "notify.send.telegram" })
        {
            Add(prefix, "Object", "Интеграции", "object");
            Add(prefix + ".publish_mode", "Choice", "Интеграции", "enum", "disabled", "dry-run", "live");
            Add(prefix + ".request_timeout", "Duration", "Интеграции", "duration");
        }
        Texts("report.publish.allure.", "Интеграции", "service_url", "project_id"); Locks("report.publish.allure.locks", "Интеграции");
        Add("report.publish.allure.auth", "Object", "Интеграции", "object");
        Add("report.publish.allure.auth.enabled", "Boolean", "Интеграции", "boolean");
        Add("report.publish.allure.auth.username", "Text", "Интеграции", "env-reference");
        Add("report.publish.allure.auth.password", "Text", "Интеграции", "env-reference");
        Add("sonar", "Object", "Интеграции", "object");
        Add("sonar.properties_file", "Path", "Интеграции", "path");
        Add("sonar.server_url", "Text", "Интеграции", "string");
        Add("sonar.token_env", "Text", "Интеграции", "env-name");
        Add("sonar.scanner", "Object", "Интеграции", "object");
        Texts("sonar.scanner.", "Интеграции", "image", "context", "host_project_root", "cache_volume");
        Add("sonar.scanner.transport", "Choice", "Интеграции", "enum", "auto", "mount", "copy");
        Add("sonar.scanner.timeout", "Duration", "Интеграции", "duration");
        fields["sonar"] = fields["sonar"] with { Tooltip = "Отправка анализа без ожидания Quality Gate. Настройки проекта находятся в sonar-project.properties." };
        fields["sonar.scanner.host_project_root"] = fields["sonar.scanner.host_project_root"] with { Tooltip = "Абсолютный Linux-путь checkout на Docker-хосте. Требует разрешения sonar_mounts для выбранного endpoint." };
        foreach (var provider in new[] { "gitflic", "gitlab" })
        {
            var prefix = "release.publish." + provider;
            Texts(prefix + ".", "Интеграции", "api_url", "project", "token", "registry_token");
            Add(prefix + ".connect_timeout", "Duration", "Интеграции", "duration");
            Add(prefix + ".snapshot_retention", "Number", "Интеграции", "nonnegative-integer");
        }
        Add("release.publish.gitlab.insecure_skip_tls_verify", "Boolean", "Интеграции", "boolean");
        Texts("notify.send.", "Интеграции", "title", "locale", "timezone");
        Texts("notify.send.telegram.", "Интеграции", "api_url", "chat_id", "token");
        Add("cleanup", "Object", "Проект", "object"); Add("cleanup.enabled", "Boolean", "Проект", "boolean"); Add("cleanup.timeout", "Duration", "Проект", "duration");
        var nullable = new HashSet<string>(StringComparer.Ordinal)
        {
            "project", "default_profile", "default_pipeline", "executor", "infobase", "profiles.*.executor", "profiles.*.infobase",
            "prepare.migration.close_epf", "prepare.after.*.cwd", "prepare.after.*.timeout",
            "report.publish.allure", "report.publish.allure.auth", "report.publish.allure.auth.username", "report.publish.allure.auth.password",
            "release.publish.gitflic", "release.publish.gitflic.registry_token", "release.publish.gitlab", "release.publish.gitlab.registry_token", "notify.send.telegram",
            "pipelines.*.*.timeout", "pipelines.*.*.retry", "pipelines.*.*.command", "pipelines.*.*.args", "pipelines.*.*.cwd", "pipelines.*.*.env"
        };
        foreach (var prefix in new[] { "infobase", "profiles.*.infobase" })
            foreach (var name in new[] { "seed", "user", "password", "cluster_host", "cluster_auth" }) nullable.Add(prefix + "." + name);
        return fields.Values.Select(field => field with { AllowsNull = nullable.Contains(field.JsonPath) });
    }
}
