# Разработка

## Карта репозитория

- `src/cli.rs`, `src/main.rs` — публичный CLI и отображение кодов выхода.
- `src/config/` — YAML, интерполяция, политика и валидация.
- `src/domain/`, `src/planner.rs`, `src/scheduler.rs` — модель, DAG и выполнение.
- `src/composition.rs` — production composition root и dispatch всех публичных шагов.
- `src/executor/`, `src/process.rs`, `src/runner/` — local/Docker, процессы и протокол runner.
- `src/infobase/` — файловый/серверный провайдеры и блокировки.
- `src/run_store.rs` — durable state, cleanup и reconciliation.
- `src/integrations/`, `src/steps/` — публикации и встроенные операции.
- `tests/` — CLI black-box и контрактные наборы.

`v8-runner` всегда внешний процесс; не добавляйте его как Rust-зависимость.

Домашние GitHub runners и передача артефактов по LAN описаны в
[tools/ci/README.md](../tools/ci/README.md). До завершения приёмки controller
остаётся в режиме `observe`; локальные изменения workflow ещё не опубликованы.

## Разработка через тесты

```powershell
cargo test --locked --all-targets --all-features
cargo fmt -- --check
cargo clippy --locked --all-targets --all-features -- -D warnings
```

Основные наборы: `config`, `planner`, `scheduler`, `process`, `run_store`, `runner_compat`,
`file_infobase`, `server_provider`, `docker_executor`, `release_and_integrations`, `e2e_cli`.
Последний запускает CLI с fake runner и проверяет команды, артефакты, коды, отмену и production
dispatch через file/server/Docker, PrepareStep, RunnerClient, TestStep, ExecStep, CF builder и
publishers. CLI использует `run_serial`, так как executor хранит состояние и меняет `RunStore`;
параллельный `Scheduler::run` остаётся для независимых fake/stateless workloads.

Начинайте с узкого падающего теста (RED), внесите минимальную правку, получите GREEN, затем
запустите связанный набор и три gate выше. Runtime-границы возвращают `Result`; `unwrap`/`expect`
в production runtime не допускаются.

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
Для сетевой HASP-лицензии задайте `ONEC_HASP_SERVER`; harness добавит только имя этой переменной
в executor config и разрешит его во временной host policy. Значение не записывается в файлы.

```powershell
cargo test --locked --features live-1c --test live_file_acceptance -- --nocapture --test-threads=1
```

2026-08-24 Docker preflight, двойной EDT acceptance и Designer acceptance прошли. Конфигурация
проекта `otus_JenkinsExample_EDT` и file migration evidence закрыты в Step 10; server acceptance
закрыт 2026-08-26 в Step 11. Остался Step 12: переключение entrypoints проекта требует отдельной
авторизации и не выполняется автоматически.
Перед Step 12 закрыта доработка VA Allure: private VAParams и output используются во всех
профилях, результаты регистрируются в RunStore и передаются `report.publish`, private output
очищается. Публичный E2E и contract tests защищают этот lifecycle; перед изменением entrypoints
проекта `otus_JenkinsExample_EDT` выполняется отдельный `sol high` review/fix.

Для EDT image обязательны исполняемый `1cedtcli` **и** доступный ему JRE/JDK. Проверяйте оба
до acceptance: `1cedtcli --help` не должен сообщать `No Java virtual machine was found`.
Проверка 2026-08-24 подтвердила Docker, runner, `ibcmd`, `rac`, client и JDK в production image.
Для запуска клиента 1С image также должен поднимать Xvfb, задавать `DISPLAY`, создавать
`nethasp.ini` из `ONEC_HASP_SERVER` и разрешать безопасный запуск CI-обработок. Designer contour
копирует VA EPF, VAParams и features только во временную Designer-копию; её `src` монтируется rw,
поскольку Designer обновляет `ConfigDumpInfo.xml`. Исходные EDT/XML-проекты harness не изменяет.

## Выпуск

`.gitflic-ci.yml` запускает тесты, форматирование, Clippy и `cargo audit` версии `0.21.2`.
Сборка закреплена на минимально поддерживаемом Rust 1.98 (`rust-version` в `Cargo.toml`).
Матрица: `x86_64-pc-windows-msvc` (ZIP), `x86_64-unknown-linux-gnu` и
`x86_64-unknown-linux-musl` (tar.gz). Для архива создаётся SHA-256; распакованный бинарный файл
проходит `v8-ci --help`.

## Совместимость runner

Минимальная версия раннера — `0.11.2`; новые версии допускаются, если сохраняют используемый протокол. Образцы лежат в `tests/fixtures/runner/`.

1. Добавьте обезличенные fixtures успеха, test failure и infrastructure failure.
2. Получите RED в `runner_compat`; не ослабляйте неизвестные поля глобально.
3. Добавьте явный адаптер версии, сохранив различие test/config/infra/cancelled.
4. Проверьте редактирование, лимит вывода и malformed JSON/JUnit.
5. Прогоните fake-runner E2E, затем отдельный opt-in live-контур.
6. Вместе обновите пример и документацию.

См. также [архитектуру](architecture.md) и [конфигурацию](configuration.md).

## Проверки syntax и графа

Контракт реального runner и ограничения Designer: [syntax-runner-contract.md](development/syntax-runner-contract.md). Примеры двух графов и file/server назначений: [examples/syntax-needs](../examples/syntax-needs/README.md).

`cargo test --locked --test config --test graph_pipeline --test syntax_steps --test e2e_cli --test continuation --test handoff` проверяет конфигурацию, лимиты и пересечение workers, независимые базы, исключения/JUnit, сегментированный запуск и продолжение. Тест `cli_graph_through_va_then_continue_syntax_and_report` меняет исходный файл исключений и удаляет runner-конфигурацию после первого сегмента, затем проверяет отсутствие повторного push/тестов и общий dry-run отчёт.

В live harness добавлен `edt_syntax_clean_error_and_exception_on_host_and_docker`.
Помимо четырёх переменных `V8_CI_ACCEPTANCE_*` существующего контура, ему нужен
`V8_CI_ACCEPTANCE_SYNTAX_MODULE`: относительный путь к `Module.bsl` серверного
общего модуля в EDT-проекте. Исходный проект и seed не изменяются: тест работает
с отдельными копиями, добавляет вызов несуществующей процедуры и затем исключает
его буквальным фрагментом имени. Исходная конфигурация должна проходить режим
`server` без диагностик. Проверяются host/file и docker/file, exit code, JUnit,
счётчики до/после исключения и единственная попытка prepare/syntax. Каталоги
с фактическими результатами сохраняются и печатаются в выводе теста. При
отсутствии переменных тест сообщает о пропуске; зелёный итог harness в таком
окружении не подтверждает реальную проверку 1С.

GUI: `dotnet test gui/V8Ci.Gui.Tests/V8Ci.Gui.Tests.csproj -c Release --filter "Category!=Packaging&Category!=Workstation"`. Для полного сценария формы → сохранение → настоящий CLI plan задайте V8CI_GUI_PUBLISH_DIR на каталог актуального локального релиза и запустите Packaging tests. Не считайте fake-runner, HTTP stub или dry-run подтверждением реальной 1С/Allure-публикации.
