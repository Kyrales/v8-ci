# Infobase Corruption Diagnostics Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking. Для этой небольшой связанной правки рекомендовано исполнение основным агентом; реализация этим документом не начинается.

**Goal:** Объяснять подтверждённое повреждение серверной ИБ при RestoreIB одной дополнительной английской строкой CLI и кодом причины в существующем результате шага, сохраняя диагностику и исключая бессмысленные повторы.

**Architecture:** Распознавать сигнатуру на границе платформенной операции, переносить типизированную причину через provider в существующий FailureReason. Подробности оставлять в журналах процессов/этапов и run state; короткое сообщение выводить при завершении исходного шага. Использовать существующую историю попыток для continuation и существующие механизмы locks/cleanup.

**Tech Stack:** Rust 2024, существующие ProcessPort/ExecutorContext, Tokio, thiserror, RunStore, ProgressReporter, cargo tests; новых зависимостей нет.

**Статус исполнения:** завершено в `fix/17_infobase_corruption`. Названия и размещение фактических проверок, замечания Sol high и итоговые результаты приведены в [отчёте проверки](../specs/2026-11-19-infobase-corruption-diagnostics-verification.md). Tasks 2–3 объединены в один согласованный коммит из-за общих изменений scheduler/graph. Дальнейшая интеграция ветки не выполнялась.

**Spec:** `docs/superpowers/specs/2026-11-19-infobase-corruption-diagnostics-design.md` — включая уточнения ревью `gpt-6.1-sol`, reasoning `high`.

## Global Constraints

- Только узкий fix расшифровки infra-failed: без SQL, bootstrap healthcheck, новых CLI-команд, ремонта и изменения dirty-маркеров.
- Машинная причина: `server.infobase.corrupted`; прежние infra-failed и инфраструктурный exit code CLI сохраняются.
- Распознавание только при `ProcessStatus::Exited(code)`, `code != 0`, для `server-restore` и `server-restore-unauthenticated`, по их stdout/stderr.
- Подтверждённая сигнатура: `Информационная база разрушена`. Не выдумывать другие языковые варианты.
- Одна новая поясняющая строка на исходный отказ; результат дополняет существующий `Step completed`, без отдельного дублирующего результата.
- CLI остаётся английским; исходный вывод платформы в диагностике сохраняется с редактированием секретов.
- `Tests were not started` относится только к конкретному отказу materialize тестовой ИБ; barrier, prepare и соседним группам эта фраза не приписывается.
- Не обходить quiescence, блокировку публикации и освобождение ресурсов ради сохранения primary reason.
- Нельзя терять primary corrupted при secondary cleanup; допускается отдельный terminal reason безопасности с сохранением первичной причины в артефактах исходного шага.
- Live-стенд, если понадобится: только `F:/1C/Projects/otus_JenkinsExample_EDT/`, серверные ИБ otus_jenkins_example. Повреждение базы воспроизводить fixtures, не на реальной ИБ.
- После изменения приложения обязательна стандартная сборка `./build-release.ps1` без `-OutputDirectory` и проверка всего комплекта `build/release`.

## Review Focus

- Повреждение обнаружено только на unauthenticated fallback после иной первой ошибки: код corrupted сохраняется, третьего восстановления нет — Task 1.
- stdout содержит сигнатуру, но операция успешна, прервана или завершена сигналом: ложного corrupted и отключения retry нет — Task 1.
- Corrupted сочетается с ошибкой allow_sessions или неquiescent ресурсами: primary остаётся в диагностике, защитные блокировки действуют — Tasks 2–3.
- Одна VA-группа не стартовала, другая успела выполнить тесты: barrier не приписывает всем corrupted/незапуск — Task 3.
- После continue имеется старая failed-попытка и более новая terminal-попытка либо старый run без reason: не воскресить устаревшую причину, старый формат поддержать — Task 3.

---

## Подготовка исполнения и карта файлов

При начале реализации проверить текущую ветку, незакоммиченные изменения и attachments. Анализ начинался на `codex/fix-infobase-health`, но общая рабочая копия впоследствии переключилась на `fix/16_gitflic_snapshot_retention`. Не коммитить fix в чужую ветку и не переключать общую копию вслепую. Использовать `superpowers:using-git-worktrees` для подходящего изолированного checkout, проверить актуальность базы ветки. Перенести туда согласованные design и plan.

`docs/superpowers/` игнорируется текущим `.gitignore`: для сохранения документов в Git добавить именно эти два файла через `git add -f`, не менять правило игнорирования целиком. Коммиты ниже относятся к рабочей ветке реализации, не к текущей общей ветке.

| Файлы | Ответственность |
| --- | --- |
| `src/infobase/mod.rs`, `src/infobase/server.rs` | Типизированный контекст corrupted, перенос через Operation/SessionBarrier/InfobaseError |
| `src/composition.rs` | Классификация вывода RestoreIB, auth-fallback, prepare/test/syntax composition, legacy VA retry/barrier |
| `src/steps/test.rs`, `src/steps/syntax/executor.rs` | Передача причины materialize, корректный контекст незапуска |
| `src/steps/prepare.rs` | Только если понадобится accessor для вложенного PrepareError::Infobase; сама подготовка не меняется |
| `src/scheduler.rs`, `src/scheduler/graph.rs` | Retry, завершение шага, continuation и агрегация barrier |
| `src/run_store.rs` | Чтение сохранённой причины последней попытки, сохранение primary при secondary cleanup |
| Существующие тестовые файлы и `tests/fixtures/runner/` | Fixtures и проверки поведения публичного пути |

Не выделять новые подсистемы или общие каталоги ошибок ради единственной причины. Не добавлять поля в StepState или FailureReason, если достаточно существующих code/message и журналов процессов.

### Task 1: Классификация RestoreIB и типизированная причина

**Files:** Modify `src/composition.rs`, `src/infobase/mod.rs`, `src/infobase/server.rs`; test в существующих `composition::tests` и `tests/server_provider.rs`; create fixture `tests/fixtures/runner/server-restore-corrupted-ru.txt` с сообщением из постановки и искусственными реквизитами.

**Interfaces:**
- Общий тип `InfobaseCorruption` в `infobase/mod.rs`: `server: String`, `reference: String` (имя Ref), `operation: &'static str`, `exit_code: i32`, `diagnostic: String`.
- Вариант `ServerOperationError::InfobaseCorrupted { failure: InfobaseCorruption }`.
- Accessor `ServerProviderError::corruption(&self) -> Option<&InfobaseCorruption>` обходит Operation и SessionBarrier.primary.
- Вариант `InfobaseError::ServerCorrupted { failure: InfobaseCorruption, context: String }` и accessor `InfobaseError::corruption(&self) -> Option<&InfobaseCorruption>`; context сохраняет полное составное объяснение, не определяет машинный код.
- Приватный helper `RuntimeServerOperations::restore_command(&self, operation: &'static str, reference: &str, args: Vec<OsString>, cancellation: CancellationToken) -> Result<ProcessOutput, ServerOperationError>` сохраняет контекст операции и вызывает общий executor-путь.

- [ ] **1. Написать failing tests** `restore_corruption_requires_nonzero_exit_and_restore_operation` и `restore_corruption_preserves_redacted_context`: stdout/stderr, BOM/CRLF и обёртки дают corrupted; exit 0, Signaled/Unknown, произвольный exit 1, похожий текст и иная операция — нет. Проверить ref/server/exit и отсутствие искусственного секрета в диагностике.
- [ ] **2. Проверить красный результат:** `cargo test --lib restore_corruption -- --nocapture`. Ожидается провал новых assertions/отсутствие нового интерфейса, не случайная ошибка окружения.
- [ ] **3. Реализовать минимальный общий путь команды:** выделить существующий executor-вызов из `command` в приватный `command_output` с той же сигнатурой и сырым ProcessOutput; обычный command оставляет прежнюю проверку exit. restore_command использует тот же вызов, проверяет допустимый status/сигнатуру и создаёт typed error с безопасным `server_command_failure`. Не дублировать запуск процессов и не распознавать сигнатуру в Display или произвольном файле.
- [ ] **4. Исправить restore match:** corrupted первой попытки возвращается сразу; corrupted fallback возвращается типизированным, не упаковывается в Failed. Сохранить диагностику первой ошибки при отказе fallback. Timeout/cancel/uncertain сохраняют прежнюю семантику. Проверить оба сценария scripted ProcessPort: одна команда при corrupted первой попытки; ровно две при обычной первой ошибке и corrupted fallback; существующий успешный auth-fallback работает.
- [ ] **5. Перенести тип через infobase_error**, включая SessionBarrier.primary, не потеряв составной context; добавить `server_provider_corruption_survives_session_barrier` и прогнать `cargo test --test server_provider`, `cargo test --lib restore_corruption` и существующий `failed_server_command_reports_redacted_process_output`. Ожидается PASS.
- [ ] **6. Коммит:** `fix: classify platform-reported infobase corruption during restore`.

### Task 2: Причина во всех потребителях и запрет повторов

**Files:** Modify `src/steps/test.rs`, `src/steps/syntax/executor.rs`, `src/composition.rs`, `src/scheduler.rs`, `src/scheduler/graph.rs`; при необходимости `src/steps/prepare.rs`. Tests: `tests/test_steps.rs`, `tests/syntax_steps.rs`, `tests/scheduler.rs`, `tests/graph_pipeline.rs`, существующие `composition::va_block_tests`.

**Interfaces:**
- Потребляет `InfobaseError::corruption()` из Task 1; создаёт существующий `FailureReason::new("server.infobase.corrupted", concise_message)` без обратного разбора строк.
- Добавить `FailureReason::is_non_retryable(&self) -> bool`, возвращающий true только для `server.infobase.corrupted`; остальные причины сохраняют текущие решения о retry.
- Короткое message содержит фактические server/Ref и операцию. Для отказа materialize test message в точности: `Infobase "<Ref>" on "<server>" is corrupted; RestoreIB failed, tests were not started.` Для prepare: `Infobase "<Ref>" on "<server>" is corrupted; RestoreIB failed.` Для syntax: окончание `RestoreIB failed, the syntax check was not started.`

- [ ] **1. Написать failing tests** `corrupted_materialization_keeps_reason_and_never_starts_runner` для YAxUnit/VA/syntax; prepare сохраняет тот же код без утверждения о тестах. Проверить, что общий test.provider/syntax.execution/prepare.execution не заменяет typed corrupted.
- [ ] **2. Написать проверки retry** для legacy VA, serial scheduler syntax и graph VA: при `retry: 1` corrupted вызывает materialize один раз; временная infra-ошибка продолжает разрешённые повторы. Опорные тесты: `production_va_retries_only_failed_group_on_fresh_database`, `syntax_retries_infrastructure_but_never_confirmed_syntax_errors`.
- [ ] **3. Проверить красный результат:** `cargo test --test test_steps corrupted`, `cargo test --test syntax_steps corrupted`, `cargo test --test scheduler corrupted`, `cargo test --test graph_pipeline corrupted`, `cargo test --lib va_block_tests`. Зафиксировать провалы новых проверок.
- [ ] **4. Изменить только обработку типизированного отказа materialize/stage** в test/syntax и prepare composition. Полный отредактированный context писать в существующий stage log, короткое message — в FailureReason. Уже существующий журнал процесса сохраняет stdout/stderr и exit; проверить, что для нового пути есть привязка ProcessLogContext, и не подменять эти подробности коротким message.
- [ ] **5. Запретить retry во всех трёх местах:** перед legacy VA retry/quiescence веткой; в `retryable_outcome`; отдельным внешним условием вокруг дополнительного VA infra-retry в graph. Запрет fallback реализован Task 1. Safety checks освобождения ресурсов и блокировки публикации оставить действующими.
- [ ] **6. Добавить compound-failure test:** corrupted + allow_sessions error / unsafe resources. До замены outcome на cleanup-uncertain записать первичный код для исходного шага существующим `record_error`; сохранить secondary error отдельно. При обычном успешном cleanup не дублировать первичную запись, которую делает finish_stage. Проверить сохранение dirty/barrier состояния и отсутствие retry.
- [ ] **7. Прогнать изменённые suites:** `cargo test --test server_provider --test test_steps --test syntax_steps --test scheduler --test graph_pipeline` и `cargo test --lib va_block_tests`. Ожидается PASS, включая auth/retry/cleanup регрессии.
- [ ] **8. Коммит:** `fix: preserve corruption reason and prevent futile restore retries`.

### Task 3: Короткий CLI, сохранение причины при continue и barrier

**Files:** Modify `src/scheduler.rs`, `src/scheduler/graph.rs`, `src/composition.rs`, `src/run_store.rs`. Tests: unit tests рядом с finish_stage, `tests/progress.rs`, `tests/continuation.rs`, `tests/graph_pipeline.rs`, `tests/e2e_cli.rs`.

**Interfaces:**
- Getter `RunStore::latest_attempt_failure(&self, step: &str) -> Option<(&str, &str)>`: code/message только последней terminal infra-failed попытки, если reason существует. Не искать произвольный старый corrupted по всей истории.
- Изменить приватный `persisted_outcome(state: StepState, failure: Option<FailureReason>) -> StepExecutionOutcome`; все callers передают сохранённую причину из RunStore, клонируя getter values через `FailureReason::new`. Старые run без reason дают прежний голый InfraFailed; StepState и формат JSON не менять.
- Приватный `step_completion_message(id: &StepId, outcome: &StepExecutionOutcome) -> String` сохраняет старую строку для остальных исходов; для corrupted добавляет `[server.infobase.corrupted]` и подходящий суффикс незапуска.

- [ ] **1. Написать failing CLI test** с fake RAC/Designer, опираясь на `public_run_composes_server_provider_with_rac_and_designer_ports` и fake-server helpers в `tests/e2e_cli.rs`. Для VA corrupted с обычным cleanup проверить stderr:

  ```text
  Infobase "otus_jenkins_example_ci_va" on "kantor2" is corrupted; RestoreIB failed, tests were not started.
  Step completed: v8.test.va.1; outcome=infra-failed [server.infobase.corrupted]. Tests were not started.
  ```

  Первое сообщение встречается один раз, второе заменяет прежний Step completed; новых строк про exit/fallback/retry/barrier нет. Проверить привычные timestamp/prefix, ненулевой прежний infra exit и отсутствие секретов в CLI/run JSON/stage logs.
- [ ] **2. Написать failing tests** `continuation_restores_latest_corruption_reason`, `continuation_does_not_resurrect_old_corruption`, `continuation_accepts_legacy_infra_failure_without_reason`. Проверить, что восстановление terminal шага не повторяет пояснение и не выполняет RestoreIB заново.
- [ ] **3. Добавить mixed-group barrier test:** VA1 corrupted до старта, VA2 реально выполняет тесты и завершается иной причиной. В артефактах остаются оба step ID и причины, barrier — общий infra-failed; на barrier/VA2 не появляются corrupted и `Tests were not started`. Проверить и production composition barrier, и graph barrier.
- [ ] **4. Проверить красный результат** фильтрами новых tests в `e2e_cli`, `continuation`, `graph_pipeline`; затем реализовать getter и обновить оба пути восстановления persisted_outcome.
- [ ] **5. Изменить finish_stage:** для исходного corrupted шага с ProgressReporter вывести одну Error-строку из короткого FailureReason.message и расширить текущий Step completed через helper. Подробный stage log уже записан Task 2. На terminal шагах, восстановленных из состояния, повторно пояснение не выводить; barrier его не получает. Для unsafe cleanup primary остаётся в артефактах, safety outcome не подменять на corrupted.
- [ ] **6. В обеих реализациях VA barrier** сохранить существующий код va.block; в его сообщении артефакта перечислить исходные failed step ID с их доступными кодами причин. Не выбирать одну случайную группу как общую причину. Не повторять пояснение в CLI и не менять правила запуска соседних групп.
- [ ] **7. Прогнать:** `cargo test --test progress --test continuation --test graph_pipeline --test e2e_cli`, unit tests форматирования и `cargo test --test stage_log`. Ожидается PASS, в старых сценариях формат CLI прежний.
- [ ] **8. Коммит:** `fix: explain corrupted infobase failures in CLI and continued runs`.

### Task 4: Итоговая проверка и локальный релиз

**Files:** Проверка всех изменений; `build-release.ps1` используется без правок; design/plan добавляются в ветку явно, без посторонних файлов.

- [ ] **1. Проверить diff и соответствие дизайну:** `git diff --check`, `cargo fmt --check`; нет SQL/healthcheck, новых зависимостей или изменений тестового проекта. Проверить покрытие каждого пункта Review Focus конкретным тестом выше.
- [ ] **2. Выполнить итоговый регрессионный прогон:** `cargo test`. Ожидается PASS; неисправность реальной ИБ не нужна. Существующие feature-gated проверки запускать лишь если изменение действительно затронет их код, с их настроенным окружением.
- [ ] **3. Провести ревью итогового кода** с проверкой typed цепочки, всех retry-путей, mixed-group/continue/cleanup и числа новых CLI-строк; исправить существенные замечания и повторить затронутые проверки. Модель для этого будущего ревью не навязывается текущим планом: запрос sol high относился к выполненному ревью дизайна.
- [ ] **4. Собрать стандартный релиз из корня checkout:** `./build-release.ps1`. Docker должен быть доступен. При блокировке EXE работающим приложением сообщить пользователю; приложение самостоятельно не останавливать. Проверить windows/v8-ci.exe, windows/v8-ci_gui.exe, linux/gnu/v8-ci, linux/musl/v8-ci, их SHA-256 и `v8_ci_v<версия Cargo.toml>.zip` в build/release.
- [ ] **5. При работе в изолированном checkout** комплект сначала проверить там; затем обеспечить актуальные EXE по привычному пути основной рабочей копии `F:/1C/Projects/v8-ci/build/release/windows` и согласованный полный комплект build/release, не меняя её исходники и ветку. Проверить SHA-256 скопированных файлов. Заблокированные файлы не заменять с остановкой приложения.
- [ ] **6. Сохранить design/plan в ветке реализации:** `git add -f docs/superpowers/specs/2026-11-19-infobase-corruption-diagnostics-design.md docs/superpowers/plans/2026-11-19-infobase-corruption-diagnostics.md`; проверить staged diff перед коммитом. Выдать краткий отчёт: код причины, фактические проверки, путь EXE и оставшиеся ограничения. Не создавать PR и не пушить без соответствующего запроса.

## Самопроверка плана

Покрыты: оба restore operation ID; строгий exit/status; перенос через составные
ошибки; test/prepare/syntax; три retry-пути; неизменность safety-guards;
одна поясняющая CLI-строка и дополненный результат; mixed-group barrier;
последняя релевантная причина continue и старый формат; секреты; обычные
file/validate сценарии через регрессию; стандартный локальный релиз.

Live-проверка успешного DumpDBCfg из анализа не считается тестом нового
классификатора. Здоровые рабочие базы не нужно повреждать или восстанавливать,
чтобы доказать новую классификацию: публичный CLI-путь проверяется fake tools.
