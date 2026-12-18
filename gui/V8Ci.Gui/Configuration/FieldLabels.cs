namespace V8Ci.Gui.Configuration;

public static class FieldLabels
{
    public static string Get(string key) => key switch
    {
        "syntax" => "Синтаксическая проверка", "exception_file" => "Файл исключений", "modes" => "Режимы проверки",
        "scheduling" => "Выполнение этапов", "max_parallel" => "Одновременных проверок", "needs" => "После завершения этапов",
        "sonar" => "SonarQube", "scanner" => "SonarScanner", "properties_file" => "Файл настроек проекта", "server_url" => "Адрес SonarQube",
        "token_env" => "Переменная токена", "context" => "Docker context", "transport" => "Доступ к исходникам", "host_project_root" => "Checkout на Docker-хосте", "cache_volume" => "Том кеша анализаторов",
        "version" => "Версия", "Version" => "Версия Vanessa", "Lang" => "Язык", "DebugLog" => "Отладочный журнал",
        "project" => "Файл проекта runner", "tools" => "Инструменты", "workPath" => "Рабочий каталог",
        "executor" => "Среда выполнения", "infobase" => "Информационная база", "infobases" => "Именованные базы", "profiles" => "Профили",
        "pipelines" => "Pipeline", "prepare" => "Подготовка", "tests" => "Тесты", "source-set" => "Источники",
        "type" => "Тип", "timeout" => "Таймаут", "retry" => "Повторы", "tag" => "Включить теги", "untag" => "Исключить теги", "password" => "Пароль · переменная env",
        "user" => "Пользователь", "server" => "Сервер", "seed" => "Исходная база", "args" => "Аргументы",
        "env" => "Переменные окружения", "command" => "Команда", "cwd" => "Рабочий каталог", "name" => "Имя", "extensions" => "Расширения",
        "path" => "Путь", "source" => "Исходники", "artifact" => "Готовый файл", "format" => "Формат исходников",
        "total_ms" => "Общий таймаут, мс", "startup_ms" => "Таймаут запуска, мс", "run_ms" => "Таймаут выполнения, мс", "execution_timeout_seconds" => "Таймаут тестов, с",
        "КаталогФич" => "Каталог сценариев", "ДелатьОтчетВФорматеАллюр" => "Формировать Allure", "КаталогВыгрузкиAllure" or "КаталогOutputAllure" => "Каталог Allure",
        "default_profile" => "Профиль по умолчанию", "default_pipeline" => "Pipeline по умолчанию",
        "image" => "Образ Docker", "mounts" => "Подключённые каталоги", "extra_hosts" => "Дополнительные адреса хостов",
        "target" => "Путь в контейнере", "read_only" => "Только чтение", "migration" => "Обновление базы",
        "close_epf" => "Обработка завершения обновления", "use_hw_licenses" => "Аппаратные лицензии", "after" => "Команды после подготовки",
        "cluster_host" => "Адрес кластера", "ras_port" => "Порт RAS", "dbms" => "СУБД", "kind" => "Вид",
        "cluster_auth" => "Доступ к кластеру", "databases" => "Базы этапов", "locks" => "Блокировки", "mode" => "Режим",
        "root" => "Каталог", "cleanup" => "Очистка", "enabled" => "Включено", "report" => "Отчеты Allure", "publish" => "Публикация",
        "release" => "Релизы", "notify" => "Уведомления", "send" => "Отправка", "title" => "Заголовок",
        "locale" => "Язык", "timezone" => "Часовой пояс", "service_url" => "Адрес сервиса", "api_url" => "Адрес API",
        "project_id" => "ID проекта", "chat_id" => "ID чата", "token" => "Токен · переменная env", "registry_token" => "Токен реестра · переменная env",
        "publish_mode" => "Режим публикации", "request_timeout" => "Таймаут запроса", "connect_timeout" => "Таймаут подключения",
        "snapshot_retention" => "Число сохранённых снимков", "platform" => "Платформа 1С", "edt_cli" => "EDT CLI",
        "client_mcp" => "MCP-клиент 1С", "extension" => "Расширение", "designer_agent" => "Агент конфигуратора",
        "client" => "Клиент 1С", "connection" => "Строка подключения", "auth" => "Доступ", "cluster" => "Кластер",
        "standalone" => "Автономный сервер", "exchange" => "Канал обмена", "dir" => "Каталог", "web" => "Веб-публикация",
        "conf" => "Файл конфигурации", "wsdir" => "Имя публикации", "host" => "Хост", "port" => "Порт",
        "strict" => "Строгая проверка версии", "providers" => "Исполнители операций", "push" => "Загрузка исходников",
        "build" => "Сборка", "params_path" => "Файл параметров VA", "epf_path" => "Обработка Vanessa",
        "profile" => "Профиль сценариев VA", "feature_path" => "Файл или каталог сценариев", "features_to_run" => "Сценарии для запуска",
        "filter_tags" => "Включённые теги", "ignore_tags" => "Исключённые теги", "scenario_filter" => "Фильтр сценариев",
        "fail_fast" => "Остановить при первой ошибке", "timeouts" => "Таймауты", "startup" => "Запуск", "run" => "Выполнение",
        "total" => "Общее время", "base-dir" => "Базовый каталог агента", "host-key" => "Ключ хоста",
        _ => key
    };
}
