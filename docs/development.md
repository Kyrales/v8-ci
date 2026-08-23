# Разработка

## Карта репозитория

- `src/cli.rs`, `src/main.rs` — публичный CLI и отображение кодов выхода.
- `src/config/` — YAML, интерполяция, политика и валидация.
- `src/domain/`, `src/planner.rs`, `src/scheduler.rs` — модель, DAG и выполнение.
- `src/executor/`, `src/process.rs`, `src/runner/` — local/Docker, процессы и протокол runner.
- `src/infobase/` — файловый/серверный провайдеры и блокировки.
- `src/run_store.rs` — durable state, cleanup и reconciliation.
- `src/integrations/`, `src/steps/` — публикации и встроенные операции.
- `tests/` — CLI black-box и контрактные наборы.

`v8-runner` всегда внешний процесс; не добавляйте его как Rust-зависимость.

## Разработка через тесты

```powershell
cargo test --locked --all-targets --all-features
cargo fmt -- --check
cargo clippy --locked --all-targets --all-features -- -D warnings
```

Основные наборы: `config`, `planner`, `scheduler`, `process`, `run_store`, `runner_compat`,
`file_infobase`, `server_provider`, `docker_executor`, `release_and_integrations`, `e2e_cli`.
Последний запускает CLI с fake runner и проверяет команды, артефакты, коды и отмену.

Начинайте с узкого падающего теста (RED), внесите минимальную правку, получите GREEN, затем
запустите связанный набор и три gate выше. Runtime-границы возвращают `Result`; `unwrap`/`expect`
в production runtime не допускаются.

## Docker и live-проверки

Docker-контур требует feature `docker-integration` и digest-pinned образ:

```powershell
$env:V8_CI_DOCKER_TEST_IMAGE = 'registry.example/test@sha256:...'
cargo test --locked --features docker-integration --test docker_integration -- --nocapture
```

Не скачивайте production image неявно. `live-1c` — только защитный фундамент: тест проверяет
четыре входа и хеш seed, но не запускает CLI, Docker или 1С. Нужны
`V8_CI_ACCEPTANCE_EDT_PROJECT`, `V8_CI_ACCEPTANCE_XML_PROJECT`, `V8_CI_ACCEPTANCE_SEED`,
`V8_CI_ACCEPTANCE_IMAGE`.

```powershell
cargo test --locked --features live-1c --test live_file_acceptance -- --nocapture --test-threads=1
```

Фактический live-сценарий оператор выполняет отдельно после проверки Docker/image, чистого
дерева, неизменяемых входов, прав и плана отката. Он не выполнялся при создании документации.

## Выпуск

`.gitflic-ci.yml` запускает тесты, форматирование, Clippy и `cargo audit` версии `0.21.2`.
Матрица: `x86_64-pc-windows-msvc` (ZIP), `x86_64-unknown-linux-gnu` и
`x86_64-unknown-linux-musl` (tar.gz). Для архива создаётся SHA-256; распакованный бинарный файл
проходит `v8-ci --help`.

## Совместимость runner

Текущий протокол — `0.5.5`; образцы лежат в `tests/fixtures/runner/`.

1. Добавьте обезличенные fixtures успеха, test failure и infrastructure failure.
2. Получите RED в `runner_compat`; не ослабляйте неизвестные поля глобально.
3. Добавьте явный адаптер версии, сохранив различие test/config/infra/cancelled.
4. Проверьте редактирование, лимит вывода и malformed JSON/JUnit.
5. Прогоните fake-runner E2E, затем отдельный opt-in live-контур.
6. Вместе обновите пример и документацию.

См. также [архитектуру](architecture.md) и [конфигурацию](configuration.md).
