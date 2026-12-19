# Разработка и выпуск

Для CLI нужны Rust 1.98 или новее и Cargo. Для Windows GUI — .NET SDK 10
и Windows x64. Для полного комплекта релиза запустите Docker с Linux-контейнерами.

## Сборка и проверки

Перед тестами GUI и сборкой релиза закройте все окна `v8-ci_gui.exe`.
Тесты переноса настроек проверяют, запущены ли другие экземпляры приложения.
При сборке открытый EXE блокирует замену файлов в `build/release/windows`.

Выполните нужные команды из корня репозитория.

```powershell
cargo build --locked --release
cargo fmt -- --check
cargo clippy --locked --all-targets --all-features -- -D warnings
cargo test --locked --all-targets --all-features
dotnet test gui/V8Ci.Gui.Tests/V8Ci.Gui.Tests.csproj -c Release --filter "Category!=Packaging&Category!=Workstation"
```

`v8-runner` запускается отдельным процессом. Для версий `0.11.2` и `0.11.3`
используется прежний режим. Для стабильных версий от `0.19.14` проверяется
также поддержка обслуживания базы и сохранения JUnit. При смене версии
проверьте `cargo test --locked --test runner_contract --test e2e_cli`.

## Локальный релиз

```powershell
.\build-release.ps1
```

Версия берётся из `Cargo.toml`. В `build/release` проверьте `windows/v8-ci.exe`,
`windows/v8-ci_gui.exe`, `linux/gnu/v8-ci` и `linux/musl/v8-ci`, контрольные суммы
и общий архив `v8_ci_v0_2_1.zip` для версии 0.2.1. В архив входят README, руководства
и примеры конфигурации с сохранением относительных путей.

После сборки отдельно проверьте комплект Windows.

```powershell
$env:V8CI_GUI_PUBLISH_DIR = (Resolve-Path .\build\release\windows).Path
dotnet test gui/V8Ci.Gui.Tests/V8Ci.Gui.Tests.csproj -c Release --filter "Category=Packaging"
```

Тесты `Workstation` запускайте отдельно на подготовленной машине.
Они зависят от локальных инструментов и окружения.

## Docker и live-проверки

Docker-контур требует feature `docker-integration` и digest-pinned образ:

```powershell
$env:V8_CI_DOCKER_TEST_IMAGE = 'registry.example/test@sha256:...'
cargo test --locked --features docker-integration --test docker_integration -- --nocapture
```

Не скачивайте production image неявно. `live-1c` — настоящий opt-in harness. Нужны
`V8_CI_ACCEPTANCE_EDT_PROJECT`, `V8_CI_ACCEPTANCE_XML_PROJECT`, `V8_CI_ACCEPTANCE_SEED`,
`V8_CI_ACCEPTANCE_IMAGE`. Если не задана ни одна переменная, тесты пропускаются; если задана
только часть, они падают до запуска. Полный набор запускает CLI/Docker: EDT-конвейер дважды и
Designer-копию один раз. Затем проверяются разные run ID, неизменность исходных деревьев и seed,
отсутствие payload базы и принадлежащих запуску контейнеров.

```powershell
cargo test --locked --features live-1c --test live_file_acceptance -- --nocapture --test-threads=1
```

Для проверки синтаксиса дополнительно задайте `V8_CI_ACCEPTANCE_SYNTAX_MODULE` —
путь к модулю в тестовом EDT-проекте. Проверки с подменой runner или HTTP
не подтверждают запуск реальной 1С и публикацию отчётов.

## Справочные материалы

- [Архитектура](architecture.md)
- [Протокол GUI и CLI](development/gui-cli-protocol.md)
- [Контракт проверки синтаксиса](development/syntax-runner-contract.md)
- [Примеры зависимостей](../examples/syntax-needs/README.md)
- [Исполнители GitHub Actions](../tools/ci/README.md)
