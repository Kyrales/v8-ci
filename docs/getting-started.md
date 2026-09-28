# Начало работы

## Требования

- Rust 1.85 или новее и Cargo — для сборки из исходников.
- `v8-runner` версии `0.11.2` или новее с совместимым протоколом — для `run`.
- Docker CLI — только для профиля `docker`.
- Платформа 1С и лицензии — только для реальной проверки, не для `validate` и `plan`.

Host-инструменты ищутся в `PATH` и перед запуском преобразуются в канонические абсолютные
пути. Явный путь к runner можно задать через `V8_CI_RUNNER`, к Docker CLI — через
`V8_CI_DOCKER`; для server/release доступны `V8_CI_RAC`, `V8_CI_DESIGNER` и
`V8_CI_IBCMD`. Относительный путь с каталогами не принимается: используйте имя из `PATH`
или абсолютный путь.

## Сборка

```powershell
cargo build --locked --release
.\target\release\v8-ci.exe --help
```

В Linux бинарный файл называется `target/release/v8-ci`. Готовый архив проверяйте по соседнему
файлу SHA-256 до распаковки.

Workflow `.github/workflows/portable.yml` вручную собирает на GitHub-hosted runners три
переносимых artifact: Linux GNU, Linux musl и Windows MSVC. Каждый artifact содержит архив и
соседний `.sha256`; job обязательно распаковывает архив и выполняет `v8-ci --help` до загрузки.

## Первый файловый запуск

1. Скопируйте `v8ci.example.yaml` в `v8ci.yaml`.
2. Оставьте профиль `file` и задайте существующий `.1CD` или `.dt` через
   `V8_CI_FILE_SEED`. Пример также содержит GitFlic в `dry-run`, поэтому ему нужен формальный
   `V8_CI_GITFLIC_TOKEN`; удалите неиспользуемый блок `gitflic` либо задайте переменную.
3. Создайте политику хоста вне репозитория:

```yaml
allowed_env: [V8_CI_FILE_SEED, V8_CI_GITFLIC_TOKEN]
mount_roots: []
approved_shared_lock_roots: []
```

4. Выполните команды по порядку:

```powershell
$env:V8_CI_FILE_SEED = 'C:\ci-data\base.dt'
$env:V8_CI_GITFLIC_TOKEN = 'dry-run-placeholder'
$env:V8_CI_RUNNER = 'C:\tools\v8-runner.exe'
.\target\release\v8-ci.exe --config v8ci.yaml --policy C:\ci\host-policy.yaml validate --profile file
.\target\release\v8-ci.exe --config v8ci.yaml --policy C:\ci\host-policy.yaml plan ci --profile file
.\target\release\v8-ci.exe --config v8ci.yaml --policy C:\ci\host-policy.yaml run ci --profile file
```

`validate` разбирает конфигурацию и выполняет runtime-probe runner (а для Docker — контейнера).
`plan` выполняет только статическую проверку и печатает DAG в JSON: Docker, runner и HTTP он не
запускает. `run` создаёт отдельный каталог, материализует seed через выбранный провайдер и
вызывает внешний runner. Имя конвейера у `run` можно опустить при наличии `default_pipeline`;
у `plan` оно обязательно.

При публикации Release шаг `v8.make.cf` создаёт рядом CF и его checksum. Для ветки проекта
`otus_JenkinsExample_EDT` это `otus_jenkinsexample_edt_snap.cf` и
`otus_jenkinsexample_edt_snap.cf.sha256`. Любой из version tags `1.1.5.1`, `1_1_5_1`,
`v1.1.5.1`, `v1_1_5_1` создаёт `1_1_5_1.cf` и `1_1_5_1.cf.sha256`. Оба файла загружаются без
CF ZIP в Generic Package Registry, а GitFlic Release содержит две download-ссылки и не содержит
attachments.
Для live-публикации задайте API access token в `token` (REST write-права и
`REPOSITORY_WRITE`) и transport token в `registry_token` (`WRITE_REGISTRY`, `READ_REGISTRY`).

Во время `run` модуль `composition.rs` связывает выбранные настройки с реальными сервисами:
файловым или серверным провайдером базы, local/Docker executor, `PrepareStep`, `RunnerClient`,
тестовыми и произвольными шагами, сборкой CF и publishers. Публичный CLI выполняет DAG
последовательно, потому что шаги совместно меняют run store и состояние подготовленной базы.
Это не ограничение общего scheduler: его независимый интерфейс умеет параллельно выполнять
fake-нагрузки и покрыт отдельными тестами.

`--keep-failed-infobase` сохраняет базу после неуспешного запуска. После успеха payload базы
удаляется независимо от флага.

Во время `run` live-прогресс печатается в `stderr` по московскому времени (UTC+03:00): запуск и завершение run, текущий шаг,
попытки, повторы и heartbeat долгого шага раз в 60 секунд. Строки имеют вид
`[2026-08-26T15:42:18.317+03:00] [v8-ci] [INFO] ...`; итоговый JSON с `run_id` и `exit`
остаётся единственным выводом в `stdout`. После YAxUnit и Vanessa Automation progress содержит
краткий итог `total`, `passed`, `failed`, `errors` и `skipped` из структурированного ответа
`v8-runner`.

## Коды выхода

| Код | Значение |
| ---: | --- |
| `0` | Успех |
| `1` | Подтверждённое падение тестов |
| `2` | Ошибка команды или конфигурации |
| `3` | Инфраструктурная ошибка |
| `130` | Отмена Ctrl-C, Ctrl-Break или SIGTERM |

Далее: [настройка YAML](configuration.md) и [диагностика](operations.md).
