# v8-ci Corrective Work Plan

> **For agentic workers:** выполнять задачи последовательно; состояние отмечать checkbox (`- [ ]` / `- [x]`). Перед закрытием задачи запускать указанные проверки и записывать фактический результат.

**Goal:** Зафиксировать и последовательно выполнить исправительные работы, обнаруженные во время приёмочного тестирования `v8-ci` в GitFlic.

**Architecture:** Исправления продолжают существующую архитектуру `v8-ci` и не заменяют исходный план реализации. Каждая новая проблема оформляется отдельной задачей с причиной, ожидаемым поведением, тестами и критерием завершения.

**Tech Stack:** Rust 2024, Tokio, Chrono, GitFlic CI, Bash, `v8-runner`.

**Parent plan:** [`2026-08-22-v8-ci-implementation-plan.md`](./2026-08-22-v8-ci-implementation-plan.md)

## Правила ведения

- Этот документ содержит только исправления, найденные после основной реализации и при миграционном тестировании.
- Новые исправления добавляются отдельными нумерованными задачами в порядке обнаружения.
- Выполненной считается задача, для которой реализован код, пройдены тесты и сохранён фактический результат проверки.
- Машиночитаемый результат команды `v8-ci run` остаётся в `stdout`.
- Live-сообщения и диагностический прогресс выводятся в `stderr`.
- Секреты, пароли, токены, полные connection string и чувствительные аргументы процессов в live-лог не выводятся.

---

### Task 1: Показывать ход выполнения `v8-ci run` в live-логе CI

**Статус:** выполнено.

**Причина:** GitFlic показывает только `stdout` и `stderr` запущенной команды. Сейчас `v8-ci run` сохраняет состояния в `run.json`, захватывает вывод дочерних процессов во внутренние файлы и печатает в `stdout` только итоговый JSON. Дополнительно `tools/ci/run-v8-ci.sh` сохраняет `stdout` в command substitution. Поэтому долгий prepare или тест выглядит зависшим, хотя процесс продолжает работать.

**Ожидаемое поведение:** Во время выполнения пользователь видит идентификатор run, текущий step, попытку, длительность, retry, результат step и итог run. Live-сообщения появляются сразу, не повреждая итоговый JSON.

**Формат сообщения:**

```text
[<RFC3339 timestamp>] [v8-ci] [<LEVEL>] <message>
```

Требования к timestamp:

- московские дата и время (UTC+03:00);
- миллисекунды;
- обязательное смещение UTC;
- пример: `2026-08-26T15:42:18.317+03:00`.

Примеры:

```text
[2026-08-26T15:42:18.317+03:00] [v8-ci] [INFO] Run started: 78d5a1be-55f6-4737-8d44-510c91706b67
[2026-08-26T15:42:19.041+03:00] [v8-ci] [INFO] Step started: v8.prepare
[2026-08-26T15:55:43.284+03:00] [v8-ci] [INFO] Step completed: v8.prepare; outcome=succeeded; duration=00:13:24
[2026-08-26T15:55:43.301+03:00] [v8-ci] [INFO] Step started: v8.test.va; attempt=1/2
[2026-08-26T16:00:43.302+03:00] [v8-ci] [INFO] Step running: v8.test.va; attempt=1/2; elapsed=00:05:00
[2026-08-26T16:25:43.411+03:00] [v8-ci] [ERROR] Step completed: v8.test.va; outcome=infra-failed; duration=00:30:00; reason=process execution timed out
[2026-08-26T16:25:43.429+03:00] [v8-ci] [INFO] Run completed: 78d5a1be-55f6-4737-8d44-510c91706b67; exit=infra; duration=00:43:25
```

**События, обязательные для вывода:**

- начало run с `run_id` и выбранным profile;
- начало каждого step с номером попытки и допустимым числом попыток;
- heartbeat активного step каждые 60 секунд с elapsed time;
- завершение попытки и причина retry;
- завершение, пропуск или отмена step;
- завершение run с exit category и общей длительностью;
- ошибки preflight, scheduler и finalization.

**Ограничения:**

- progress писать только в `stderr`; последний объект в `stdout` сохраняет текущий JSON contract `{"run_id": ..., "exit": ...}`;
- строки должны сбрасываться немедленно, без ожидания завершения run;
- не транслировать сырые `stdout`/`stderr` дочерних процессов: они остаются в ограниченных и очищенных diagnostics-файлах;
- разрешены только безопасные имена операций и step; argv, environment и connection parameters не печатать;
- cancellation и timeout должны завершать heartbeat без оставшегося фонового task;
- порядок lifecycle-событий должен совпадать с переходами, сохранёнными в `run.json`.

**Предполагаемые изменения:**

- Create: `src/progress.rs` — форматирование и синхронная запись progress-событий в `stderr`.
- Modify: `src/lib.rs` — события начала и завершения run, preflight и finalization.
- Modify: `src/scheduler.rs` — события step lifecycle, attempts, retry и heartbeat.
- Modify: `src/main.rs` — единый формат ошибки CLI без дублирования progress-события.
- Test: `tests/progress.rs` — timestamp, уровни, redaction и flush contract.
- Modify: `tests/e2e_cli.rs` — разделение progress в `stderr` и итогового JSON в `stdout`.
- Modify: пользовательскую документацию CLI и CI после стабилизации контракта.

**План выполнения:**

- [x] Написать тест форматирования строки с фиксированным `DateTime<FixedOffset>` и миллисекундами.
- [x] Написать тест, доказывающий отсутствие секретов после применения `RedactionSet`.
- [x] Написать E2E-тест: промежуточные события находятся только в `stderr`, а `stdout` содержит прежний итоговый JSON.
- [x] Добавить минимальный progress reporter с явным flush после каждой строки.
- [x] Подключить reporter к lifecycle run и scheduler без изменения `run.json` state machine.
- [x] Добавить heartbeat раз в 60 секунд только для активного step.
- [x] Добавить сообщения attempts, retry, skipped, cancelled, timeout и terminal outcome.
- [x] Обновить простую пользовательскую документацию с примером GitFlic live-лога.
- [x] Запустить `cargo fmt --all -- --check`.
- [x] Запустить `cargo clippy --locked --all-targets --all-features -- -D warnings`.
- [x] Запустить `cargo test --locked --all-targets --all-features`.
- [x] Проверить в GitFlic: во время реального `test v8-ci` видны текущий step и heartbeat, pipeline не выглядит зависшим.
- [x] Записать в этот документ commit, pipeline/job IDs и фактический результат.

**Критерий завершения:** В GitFlic live-лог обновляется не реже одного раза в 60 секунд во время долгого step, каждая строка содержит дату, время и UTC offset, итоговый JSON сохраняет совместимость, secrets scan и все локальные проверки проходят.

---

### Task 2: Выводить progress-время по Москве

**Статус:** выполнено локально; ожидает проверки в новом GitFlic pipeline.

**Причина:** Linux-контейнер GitFlic работает в UTC, поэтому `Local::now()` выводит `+00:00`, хотя пользователю нужен единый московский часовой пояс.

**Ожидаемое поведение:** Все progress-события используют московское время UTC+03:00 независимо от timezone контейнера или host.

**План выполнения:**

- [x] Добавить тест преобразования фиксированного UTC timestamp в `+03:00`.
- [x] Перевести progress reporter на фиксированное московское смещение.
- [x] Обновить пользовательскую документацию.
- [x] Запустить локальные проверки.

**Критерий завершения:** В GitFlic каждая progress-строка содержит московское время и смещение `+03:00`.

---

### Task 3: Показывать краткие итоги YAxUnit и Vanessa Automation

**Статус:** выполнено локально; ожидает проверки в новом GitFlic pipeline.

**Причина:** lifecycle-события показывают outcome test step, но не показывают количество успешных, упавших, ошибочных и пропущенных тестов/сценариев.

**Ожидаемое поведение:** После каждой попытки YAxUnit и VA выводится структурированная строка `Test summary` с полями `total`, `passed`, `failed`, `errors`, `skipped`. Значения берутся только из JSON-контракта `v8-runner`, без разбора сырых process logs.

**План выполнения:**

- [x] Добавить тест разбора structured test summary из `v8-runner` envelope.
- [x] Передать summary из runner adapter в production scheduler progress.
- [x] Добавить E2E-проверку строк YAxUnit и VA в `stderr` при неизменном JSON в `stdout`.
- [x] Обновить пользовательскую документацию.
- [x] Запустить локальные проверки.

**Критерий завершения:** После YAxUnit и VA live-лог содержит точные итоговые счётчики, а отсутствие optional summary не меняет outcome и не нарушает выполнение pipeline.

---

## Журнал исправлений

| Task | Обнаружено | Состояние | Результат |
|---|---|---|---|
| 1. Live progress | GitFlic pipeline `#318`, job `#1314` | Выполнено | `v8-ci` commit `ae037f7`, release `v0.1.1` (предыдущая версия), SPPR commit `8ec9a647`; step lifecycle и heartbeat раз в 60 секунд подтверждены в live-логе |
| 2. Moscow time | GitFlic pipeline `#318`, job `#1314` | Выполнено локально | Root cause: timezone контейнера UTC; reporter переведён на фиксированный UTC+03:00; `fmt`, Clippy и полный test suite прошли |
| 3. Test summaries | GitFlic pipeline `#318`, job `#1314` | Выполнено локально | Добавлен вывод structured counters YAxUnit/VA из `v8-runner` envelope; E2E покрывает оба test step, отсутствие optional summary сохраняет совместимость |
