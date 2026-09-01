# Финальная приёмка поэтапного CI — план продолжения

> **Для агентных исполнителей:** ОБЯЗАТЕЛЬНЫЙ SUB-SKILL: использовать
> `superpowers:subagent-driven-development` (рекомендуется) либо
> `superpowers:executing-plans` и выполнять задачи по checkbox (`- [ ]`) с отдельными
> контрольными точками.

**Цель:** закрыть только оставшиеся проверки и эксплуатационные действия из базового
плана поэтапного CI, не повторяя уже завершённую реализацию.

**Архитектура:** реализация, границы доверия и критерии приёмки остаются определёнными
базовым планом и спецификацией. Этот файл является рабочим continuation-планом:
он фиксирует порядок оставшихся действий, разрешительные точки и evidence, а после
завершения синхронизирует итоговые checkbox базового плана.

**Технологии:** Rust 2024, `v8-ci`, `v8-runner`, 1С server/file infobases, Docker,
GitFlic CI/API, Bash, PowerShell, Telegram и Allure.

**Базовый план:**
`docs/superpowers/plans/2026-08-29-staged-ci-continuation-cleanup.md`

**Спецификация:**
`docs/specs/2026-08-29-staged-ci-continuation-cleanup-design.md`

## Правила использования этого плана

- Базовый план и спецификация остаются источниками требований и архитектурных
  ограничений; этот файл содержит только оставшиеся работы.
- Состояние выполнения оставшихся работ отслеживается здесь. Checkbox базового плана
  синхронизируются один раз в финальной задаче, чтобы два списка не расходились.
- Rust-команды выполняются toolchain `1.98.0` с `--locked`.
- Для отладки используется только SPPR checkout
  `F:/1C/Projects/RT_VT/sppr_gitflic` и его внешний env-файл; значения секретов нельзя
  печатать, копировать в artifacts или добавлять в Git.
- EDT-MCP не проверяется по прямому указанию владельца.
- Любое намеренное аварийное завершение, создание/удаление Git-тега, GitFlic Release,
  изменение retention, commit и push требуют отдельного прямого разрешения владельца.
- Перед каждым внешним изменением проверять точный commit, ветку, runner и отсутствие
  параллельного запуска, использующего те же server Ref.
- Не создавать новые shell orchestrators. Управляемая фазовая остановка допускается
  только в отдельной сборке с feature `acceptance-fault-injection`; feature выключена
  по умолчанию, а такой binary запрещено устанавливать как production binary runner-а.
- Неподдерживаемый fault нельзя подменять похожим сценарием и засчитывать как evidence:
  он остаётся заблокированным до появления согласованного административного механизма.
- Не менять версию, не создавать выпуск `v8-ci`, GitHub Release или release assets в
  рамках этого плана.
- Не включать в этот план объединение jobs `bootstrap` и `v8_ci` или новый
  `validate-and-run`: это отдельное архитектурное изменение.

## Уже подтверждено и не повторяется

- Tasks 1–14 базового плана реализованы, кроме live-negative части, вынесенной ниже.
- Task 15 Step 5 закрыт двумя чистыми file-run
  `05a67c53-3e95-4118-bedd-bba80fd42fec` и
  `ddf367bf-277a-4d17-b414-5ea106ba8252`.
- Для pipeline 397 сохранено историческое runner-evidence о создании
  `sppr-snapshot.cf.zip`, но его exact Release identity недоступна в текущем API.
  Требование branch snapshot закрыто свежим позитивным lifecycle pipeline 438:
  exact commit, `preRelease:true`, имя/размер/SHA-256 архива и retention записаны в
  evidence journal. Pipeline 400 также подтвердил обычную зелёную Linux-цепочку.
- Task 17 выполнен, commit `51e97569` прошёл scoped review `PASS / ready-to-merge`.
- Владелец 2026-08-31 подтвердил получение Telegram-сообщений в целевом чате.
- Changelog `0.1.6` подготовлен локальным commit `fd7a6ed`; push не выполнялся.

## Текущий итог выполнения

По решению владельца от 2026-09-01 дополнительные acceptance-запуски прекращены, а
оставшиеся live-проверки перенесены в продуктивную эксплуатацию. План закрыт со статусом
`ACCEPTED WITH RESIDUAL RISKS`: реализация, regression matrix, Linux lifecycle,
server/file profiles, release publication, retention и cleanup подтверждены; следующие
ограничения явно приняты владельцем и не скрываются:

- Windows-запуски №447 и №454 дошли до реального `v8.prepare`, но не дали positive
  evidence: подготовка исчерпала проектный лимит `10m`; первопричина отличия от Linux не
  установлена, и длительность EDT-сборки не считается объяснением дефекта;
- storage upload/download faults не запускались: на runner-е нет изолированного
  административного fault harness;
- live-доставка Telegram для `infra/cancel` не подтверждена из-за routing-ограничения
  GitFlic; success-доставка подтверждена владельцем;
- эти три пункта не блокируют завершение текущего плана только вследствие прямого решения
  владельца наблюдать их уже на продуктивной эксплуатации.

Успешный branch/tag lifecycle (pipelines 438 и 433), legacy cleanup и повторное ревью
Sol High уже зафиксированы ниже в соответствующих разделах и не должны запускаться
повторно без отдельной причины. Windows verification matrix сама по себе не заменяет
live-приёмку на актуальном административно установленном binary.

---

### Задача 1: Зафиксировать безопасную исходную точку

**Файлы:**

- Проверить: `F:/1C/Projects/v8-ci/Cargo.toml`
- Проверить: `F:/1C/Projects/v8-ci/Cargo.lock`
- Проверить: `F:/1C/Projects/RT_VT/sppr_gitflic/v8ci.yaml`
- Проверить: `F:/1C/Projects/RT_VT/sppr_gitflic/gitflic-ci_linux.yaml`
- Проверить: `F:/1C/Projects/RT_VT/sppr_gitflic/gitflic-ci_windows.yaml`
- Проверить без вывода значений: внешний policy и env runner-а

**Результат:** точный baseline двух репозиториев, trusted binaries и внешней среды,
от которого воспроизводятся все следующие evidence.

- [x] **Шаг 1: Проверить состояние обоих репозиториев**

  Выполнить `git status --short --branch`, `git rev-parse HEAD` и
  `git rev-parse @{upstream}` отдельно в `v8-ci` и SPPR. Не смешивать локальный
  changelog commit с SPPR acceptance commits.

- [x] **Шаг 2: Проверить trusted binaries без установки новой версии**

  Получить `v8-ci --version`, SHA-256 executable и SHA-256 из внешнего manifest на
  Linux/Windows runner. Ожидается точное совпадение executable и manifest; несовпадение
  останавливает план до исправления административной установки.

  Повторная read-only сверка 01.09.2026 выявила несоответствие целевой версии:
  Windows runner по пути `F:/1C/Projects/RT_VT/gitflic-runner/tools/v8-ci.exe` сообщает
  `v8-ci 0.1.5`, SHA-256
  `1ad9b7fb3b11c48bd2a950e4bf6bc9e798bad32f2f346e7f0ea4734fbf6671b4`. Это совпадает
  со старым manifest `0.1.5`, но не с требуемым спецификацией portable `v0.1.6`; текущий
  `Cargo.toml` также содержит `version = "0.1.6"`. Поэтому Windows positive case №447
  не засчитывается для текущей версии. По прямому разрешению владельца Windows binary
  был пересобран из чистого checkout `bf688064`, `cargo test --locked --all-features`
  прошёл, после чего заменён только
  `F:/1C/Projects/RT_VT/gitflic-runner/tools/v8-ci.exe`. Установленный файл и внешний
  manifest теперь совпадают: `v8-ci 0.1.6`, SHA-256
  `6c1724731c154e23c2d4cd415e64f68bf48ff7bb309af4239466251263d4f2c7`.

  Ранее найденный archive `target/github-artifacts/32954060182/...zip` не использован:
  его executable не поддерживал `--version` и не соответствовал контракту `0.1.6`.
  Этот факт зафиксирован как отклонённый источник, а не как release evidence.

- [x] **Шаг 3: Проверить доступность внешних зависимостей**

  Выполнить `validate --profile file` и `validate --profile server` текущим trusted
  binary. Сохранить только безопасный summary: версия `v8-ci`, версия `v8-runner`,
  результат validation и имена profile/pipeline без значений секретов.

- [x] **Шаг 4: Создать журнал evidence**

  Для каждого последующего live-case записывать: commit SHA, pipeline/job ID, runner,
  начало/окончание, exit/status, run ID, SHA/размер допустимых artifacts и итог cleanup.
  Raw-логи со внешней среды хранить только в ignored scratch-каталоге
  `.superpowers/sdd/2026-08-31-staged-ci-final-acceptance/`.

---

### Задача 2: Закрыть server-profile reservation/barrier acceptance

**Файлы:**

- Создать: `tests/acceptance_fault_injection.rs`
- Изменить: `Cargo.toml`
- Изменить: `src/infobase/server.rs`
- Создать вне Git: `/srv/gitflic-runner/acceptance/server/v8ci.server-acceptance.yaml`
- Создать вне Git: `/srv/gitflic-runner/acceptance/server/server-acceptance-policy.yaml`
- Проверить: `tests/server_provider.rs`
- Проверить: `tests/reservation.rs`
- Проверить: `tests/continuation.rs`
- Изменить только feature-gated hook: `src/infobase/server.rs`
- Изменять production-поведение только при найденном дефекте:
  `src/continuation/reservation.rs`, `src/run_store.rs`, `src/composition.rs`

**Результат:** real-environment evidence на изолированных Ref
`sppr_ci_accept_prepare`, `sppr_ci_accept_yaxunit`, `sppr_ci_accept_va`: конкурент не
может изменить prepared Ref, CF экспортируется из него, session barrier восстанавливается,
а reservation освобождается без удаления server Ref.

- [x] **Шаг 1: Получить разрешение на изолированные Ref, специальную сборку, commit и аварийные случаи**

  В разрешении зафиксировать сервер, временное окно, создание/использование трёх
  acceptance Ref, реализацию и отдельный commit feature-gated hook, сборку binary из exact
  commit, точные аварийные фазы и отсутствие параллельного acceptance run. Push этого
  commit не входит в разрешение и требует отдельного указания владельца. Production Ref
  `sppr_ci_prepare`, `sppr_ci_yaxunit`, `sppr_ci_va` не использовать. Без разрешения
  выполнять только read-only preflight и Rust regression tests.

- [x] **Шаг 2: Добавить детерминированный test-only fault hook через TDD**

  Сначала добавить RED tests, требующие для feature `acceptance-fault-injection`:

  - паузу непосредственно после durable write каждой фазы `intent`, `denied`,
    `quiesced`, `exported`;
  - атомарное создание acknowledgment-файла
    `<control-root>/<run-id>/<phase>.paused`;
  - ожидание regular non-symlink release-файла
    `<control-root>/<run-id>/<phase>.release` либо cancellation с ограниченным timeout;
  - полное отсутствие чтения acceptance env и изменения поведения без feature.

  Затем добавить feature без default-включения и минимальный hook в
  `src/infobase/server.rs` сразу после соответствующего `RunStore` write. Управление
  задаётся `V8_CI_ACCEPTANCE_PAUSE_AFTER_SERVER_BARRIER=<phase>` и
  `V8_CI_ACCEPTANCE_CONTROL_ROOT=<absolute-path>`. Эти переменные не контролируются
  `allowed_env`: доверительной границей являются отдельный launcher специального binary,
  владелец/ACL каталога control root и отсутствие feature в production binary. Hook берёт
  уже известный `run-id`, запрещает относительный/control path вне выделенного root,
  проверяет через `symlink_metadata` тип файлов и не следует по symlink. Перед каждым
  случаем launcher удаляет только exact `<control-root>/<run-id>`, создаёт его заново с
  закрытыми правами и не переиспользует stale acknowledgment/release. Production binary,
  config и policy не изменять.

- [x] **Шаг 3: Проверить RED/GREEN и обычные regression tests**

  Запустить:

  ```powershell
  cargo +1.98.0 test --locked --features acceptance-fault-injection --test acceptance_fault_injection -- --nocapture
  cargo +1.98.0 test --locked --test server_provider --test reservation --test continuation -- --nocapture
  ```

  Дополнительно запустить обычный `cargo +1.98.0 test --locked --all-features`; hook tests
  проходят, `server_provider` 14/14, `reservation` 2/2 и `continuation` 12/12.

- [x] **Шаг 4: Провести review, зафиксировать provenance и подготовить acceptance binary**

  До установки выполнить targeted review hook/tests и получить отдельное подтверждение
  владельца на commit. Зафиксировать hook отдельным commit без push. Создать clean detached
  worktree на exact commit и собирать binary только из него с locked `Cargo.lock` и
  `--features acceptance-fault-injection`. В manifest записать commit SHA, SHA-256
  `Cargo.lock`, feature set, версии `rustc`/`cargo` и SHA-256 binary; затем независимо
  сверить manifest с binary перед запуском.

  Установить специальный binary только в
  `/srv/gitflic-runner/acceptance/server/bin/v8-ci`. Создать отдельные `managed_state_root`,
  `ci_export_root`, lock root и control root ниже
  `/srv/gitflic-runner/acceptance/server/`; запускать его только отдельным acceptance
  launcher с закрытым env/ACL. Production manifest/path не изменять. Dirty worktree,
  несовпадение любого hash или отсутствие review блокирует live-run.

- [x] **Шаг 5: Создать точный внешний acceptance config**

  В ignored external config определить один profile `server-acceptance` на тех же
  executor/image и DBMS settings, но с тремя acceptance Ref. Единственный pipeline:

  ```yaml
  pipelines:
    server-acceptance:
      - step: v8.prepare
        timeout: 30m
      - step: v8.make.cf
        timeout: 23m
      - v8.cleanup
  ```

  Секции `report`, `release` и `notify` не добавлять. Выполнить `validate` и `plan`,
  сохранить config fingerprint и убедиться, что plan не содержит внешних публикаций.

- [x] **Шаг 6: Проверить acceptance Ref и session state до мутаций**

  Через штатные `v8-runner`/RAC операции убедиться, что все три Ref существуют,
  `sessions-deny=off`, нет активного acceptance owner и durable reservation предыдущего
  run. Если Ref отсутствуют, остановиться: их provisioning требует отдельного разрешения.

- [x] **Шаг 7: Запустить owner до checkpoint после `v8.prepare`**

  Запустить acceptance binary с внешними config/policy, profile `server-acceptance`,
  pipeline `server-acceptance`, уникальным CI pipeline ID, `--through v8.prepare` и
  `--handoff-out` внутри acceptance export root. Сохранить run ID/handoff и проверить,
  что reservation принадлежит exact owner, а `sppr_ci_accept_prepare` зарегистрирован
  как prepared resource.

- [x] **Шаг 8: Запустить реального конкурента**

  С другим pipeline/run ID попытаться получить тот же `sppr_ci_accept_prepare`. Ожидается
  fail-closed до restore/mutation. После отказа сравнить owner identity, mutation journal
  и server Ref: владельцем остаётся первый run, конкурент не изменил базу.

- [x] **Шаг 9: Продолжить owner через `v8.make.cf`**

  Продолжить exact run и проверить barrier sequence
  `intent → denied → quiesced → exported → cleared`. CF должен быть зарегистрирован в
  `results/release.cf`; trace/effective connection должен указывать
  `sppr_ci_accept_prepare` и не содержать промежуточного `.dt` build.

- [x] **Шаг 10: Зафиксировать аварийную процедуру до первого kill**

  Для каждого case заранее записать exact run ID, PID acceptance binary, phase, Ref,
  control root и deadline. Kill разрешён только для подтверждённого PID специального
  binary; запрещено завершать runner/service/container daemon. После kill немедленно
  запустить штатный `continue` для reconciliation. Если reconciliation не снимает
  `sessions-deny` за установленный deadline, остановить матрицу и применить к exact
  acceptance Ref заранее проверенную RAC-операцию:

  ```text
  rac infobase update --cluster=<resolved-cluster-uuid> \
    --infobase=<resolved-acceptance-infobase-uuid> --sessions-deny=off \
    <configured-rac-auth-arguments>
  ```

  UUID разрешать read-only catalog lookup непосредственно перед case; credentials брать
  только из внешнего env и не печатать. После emergency rollback выполнить
  `cleanup --run-id <exact-run-id>` и проверить все три acceptance Ref.

- [x] **Шаг 11: Выполнить crash matrix в реальной среде**

  Для фаз `intent`, `denied`, `quiesced`, `exported` выполнить отдельный run:
  дождаться acknowledgment-файла test-only hook, сверить persisted phase и exact PID,
  завершить только этот PID, затем запустить штатное recovery/continue. После каждого
  случая проверить:
  session access восстановлен, повторный export не выполняется после `exported`,
  ambiguous destination завершается fail-closed, barrier intent очищен только после
  успешного `allow_sessions`. Следующий case запрещён, пока предыдущий не завершил cleanup
  и read-only RAC preflight.

- [x] **Шаг 12: Выполнить cleanup и итоговую проверку**

  Проверить освобождение reservation/locks, пустые `database_payloads` и
  `cleanup.remaining`, отсутствие owned containers и сохранение всех трёх server Ref.
  Удалить специальный acceptance binary/control files; production binary/manifest должны
  остаться неизменными. Только после этого отметить Task 15 Step 6 базового плана
  выполненным.

---

### Задача 3: Закрыть negative bootstrap

**Файлы:**

- Проверить/временно изменить: SPPR GitFlic YAML на отдельной acceptance-ветке
- Проверить: внешний trusted release manifest
- Не изменять: production binary и постоянный runner policy

**Результат:** доказательство, что missing/untrusted binary останавливает pipeline до
создания invocation и любых ресурсов.

- [x] **Шаг 1: Получить полное разрешение на одну временную Git-цепочку**

  Назвать SPPR repository/branch, exact YAML diff, временный commit, push, ожидаемый
  failed pipeline, revert commit и revert-push. Разрешение только на запуск pipeline не
  считать разрешением на Git-мутации. Не запускать несколько вариантов параллельно.

- [x] **Шаг 2: Подменить только путь или checksum ожидания**

  В acceptance-job направить bootstrap на отсутствующий executable либо на копию,
  checksum которой не совпадает с manifest. Не менять реальный административный binary.

- [x] **Шаг 3: Проверить fail-closed результат**

  Ожидается: bootstrap/job `FAILED`, downstream jobs не стартуют, в managed state нет
  нового invocation/reservation/resource, ошибка не считается allowed failure.

- [x] **Шаг 4: Вернуть YAML в исходное состояние**

  Создать согласованный revert commit, выполнить revert-push, дождаться terminal pipeline
  и сверить YAML с baseline SHA-256. Только затем переходить к следующей матрице.

---

### Задача 4: Выполнить live green и failure matrix GitFlic

**Файлы:**

- Проверить/временно изменить: `gitflic-ci_linux.yaml`
- Проверить/временно изменить: `gitflic-ci_windows.yaml`
- Проверить: `tools/ci/tests/test-gitflic-ci.sh`
- Проверить: `tools/ci/tests/test-remote-pipeline.ps1`

**Результат:** terminal evidence Linux/Windows positive chains и контролируемых отказов
transport/continuation/cleanup.

Каждый GitFlic case выполняется только после разрешения, явно включающего SPPR repository,
branch, exact YAML diff, commit, push, pipeline trigger, revert commit и revert-push.
Cases выполняются последовательно; следующий не запускается до terminal status и rollback
предыдущего.

- [x] **Шаг 1: Зафиксировать уже имеющийся Linux positive evidence**

  Повторно проверить через GitFlic API terminal status и jobs pipelines 397 и 400,
  commit identity, один physical runner, bounded handoff и отсутствие checkout в
  continuation jobs. Исторический screenshot без API/status не достаточен.

- [x] **Шаг 2: Завершить Windows live-проверку с зафиксированным остаточным риском**

  Pipeline должен выполнить `v8_ci → report_publish → cleanup` на logical pipeline
  `ci` и завершиться зелёным. Доказательство отсутствия Telegram составное: live job
  graph не содержит notify job; static config-resolution test подтверждает отсутствие
  чтения Telegram env; runtime E2E направляет Telegram endpoint на request counter и
  подтверждает `0` запросов. Один только live job graph недостаточен.

  01.09.2026 выполнен отдельный реальный запуск №447 на `windows-docker-78`: временный
  commit `082aad01` подменял только активный Linux-config на точный Windows-граф, после
  terminal status штатный файл восстановлен отдельным commit `1f3a92c9` (содержимое
  сверено с родительским commit побайтно). `bootstrap=SUCCESS`, `v8_ci=WARNING`,
  `report_publish=WARNING`, `cleanup=FAILED`. По trace job `1858` Windows-адаптер и
  `v8-ci 0.1.5` стартовали корректно, однако `v8.prepare` исчерпал заданный в SPPR
  внутренний лимит `10m` и завершился `outcome=infra-failed`; `v8.test.yaxunit` и
  `v8.test.va` были пропущены как dependency. Поэтому запуск не является positive
  evidence.

  После административной установки `v8-ci 0.1.6` выполнен повторный pipeline №454:
  `bootstrap=SUCCESS`, `v8_ci=WARNING`, `report_publish=WARNING`, `cleanup=FAILED`;
  `v8.prepare` снова исчерпал лимит `10m`. Это подтверждает воспроизведение симптома,
  но не его причину. Утверждение, что причиной является нормальная длительность EDT на
  Windows, отозвано: Windows должна собираться так же, как Linux, а различие остаётся
  недиагностированным. Временный Windows routing удалён commit `ebdcfde9`, pipeline
  восстановления №455 отменён. По прямому решению владельца новые тестовые pipelines не
  запускаются; диагностика переносится в продуктивную эксплуатацию как остаточный риск.

- [x] **Шаг 3: Зафиксировать точную fault matrix**

  До запуска заполнить таблицу; case без согласованного детерминированного механизма
  остаётся `blocked` и не засчитывается:

  | Case | Точный механизм | Создаётся run | Ожидаемый native/GitFlic итог | Cleanup | Rollback |
  | --- | --- | --- | --- | --- | --- |
  | producer timeout | временно `v8.prepare timeout: 1ms` | да, если bootstrap прошёл | timeout/infra, pipeline failed после cleanup | exact managed run | revert-push |
  | producer cancel | вручную cancel exact `v8_ci` только после строки `Run started: <run-id>` | да | canceled, не подменять timeout | штатный cleanup job, иначе explicit `cleanup --run-id` как recorded fallback | без YAML либо revert-push |
  | missing handoff | producer сохраняет managed outcome, acceptance artifact path указывает на заведомо отсутствующий подкаталог | да | consumer exit `3`, без re-prepare | cleanup с `artifacts: false` | revert-push |
  | malformed handoff | acceptance-only команда после producer меняет один байт `handoff.json` перед upload | да | integrity exit `3` | cleanup с `artifacts: false` | revert-push |
  | malformed `needs` | YAML с несуществующим job | нет: config отклоняется до run | GitFlic config/pipeline failed | cleanup неприменим, что фиксируется явно | revert-push |
  | missing workspace | acceptance job удаляет только заранее проверенный exact job workspace после `cd /`, затем вызывает consumer | managed run уже есть | consumer fail-closed, без checkout/re-prepare | lookup по CI context | revert-push |
  | artifact upload failure | только согласованный runner/storage fault harness | зависит от точки fault | producer outcome сохранён до upload | cleanup без artifact | admin rollback |
  | artifact download failure | только согласованный runner/storage fault harness | да | consumer не исполняет шаг | cleanup без artifact | admin rollback |

- [x] **Шаг 4: Выполнить поддерживаемые producer timeout/cancel cases**

  Для каждого сохранить run ID, native outcome, handoff state, exact cleanup lookup и
  terminal GitFlic status. После cancel не считать cleanup доказанным, если он выполнен
  только вручную: отдельно записать ограничение поведения GitFlic. Cases `421`/`422`
  зафиксировали cancellation routing limitation, а корректный producer-timeout case
  `423` зафиксировал `v8_ci=WARNING` без запуска тестов; временные изменения откатаны.

  Дополнительное production evidence без временной модификации: pipeline `440` на
  restore commit `8b0200a1` завершился `WARNING` за 2523 s после штатного retry VA.
  Прикладной тест упал на отсутствующей строке даты в таблице 1С, однако GitFlic
  последовательно выполнил `report_publish=WARNING`, `notify_send=WARNING` и
  `cleanup=SUCCESS`. Это подтверждает continuation/cleanup после реального
  `test-failed`, но не заменяет controlled timeout/cancel acceptance cases.

- [x] **Шаг 5: Выполнить supported handoff/adapter cases**

  Последовательно выполнить missing handoff, malformed handoff и malformed `needs` по
  таблице. Для malformed `needs` ожидается отсутствие run и неприменимость cleanup, а не
  вымышленное доказательство cleanup exact run.

  Подтверждено: malformed `needs` выполнен в pipeline 425 (config failed до создания
  jobs), missing handoff — в pipeline 427, malformed handoff — в pipeline 429. Во всех
  случаях producer ограничивался `v8.prepare`, consumer fail-closed, а exact managed
  cleanup освободил зарегистрированные ресурсы. Временные изменения YAML возвращены
  commit `3aeb3f8f`; контракт GitFlic прошёл, восстановительный pipeline 430 отменён до
  запуска producer-а.

- [x] **Шаг 6: Выполнить missing workspace только после проверки exact path**

  До удаления вывести resolved absolute job workspace и доказать, что он находится ниже
  конкретного runner build root. Удалять только этот exact workspace, не использовать
  glob, `$HOME`, workspace root или общий build root.

  Подтверждено pipeline 431: `report_publish` проверил и удалил только
  `/srv/gitflic-runner/build/job-94c103ec-5d6e-4d34-9f9f-3759ba231910` после `cd /`;
  runner-retained job directory не затронут. Consumer завершился fail-closed без checkout
  и без повторной подготовки. Exact managed run `858d8f18-db66-4371-95d2-a1ccd0edfb89`
  завершён cleanup по CI context: `database_payloads=[]`, `cleanup.remaining=[]`, owned
  container отсутствует. Временный YAML возвращён commit `552af950`; production-contract
  прошёл, pipeline 432 отменён до запуска bootstrap/producer.

- [x] **Шаг 7: Зафиксировать исключение storage faults из текущей приёмки**

  Если у GitFlic runner/storage нет отдельного административного fault harness для
  upload/download, отметить оба cases `blocked`, записать требуемый механизм и запросить
  у владельца решение: предоставить harness либо явно исключить эти live cases из
  приёмки. Не создавать глобальный storage outage на production runner.

  Проверено: отдельного административного harness в repository, runner configuration и
  CI tools нет. `artifact upload failure` и `artifact download failure` остаются
  `BLOCKED / NOT RUN`. Владелец 2026-09-01 остановил дополнительные acceptance-тесты и
  принял перенос этих двух cases в продуктивную эксплуатацию. Они исключены из текущей
  приёмки, но не отмечаются как успешно проверенные.

- [x] **Шаг 8: Восстановить production YAML и прогнать contracts**

  Запустить:

  ```powershell
  & 'C:\Program Files\Git\bin\bash.exe' tools/ci/tests/test-gitflic-ci.sh
  pwsh -NoProfile -File tools/ci/tests/test-remote-pipeline.ps1
  ```

  Ожидается: оба теста PASS, temporary acceptance rules отсутствуют, рабочее дерево
  содержит только заранее согласованные постоянные изменения.

  Повторно после Windows case №447: штатный Linux YAML восстановлен commit
  `1f3a92c9` и побайтно совпадает с состоянием до временной подмены; созданный этим
  restore-push конвейер №452 отменён до старта. Контракты
  `test-gitflic-ci.sh` и `test-remote-pipeline.ps1` повторно прошли 01.09.2026.

---

### Задача 5: Закрыть external publication evidence

**Файлы:**

- Проверить: `src/integrations/gitflic.rs`
- Проверить: `src/integrations/telegram.rs`
- Проверить: `src/steps/make_cf.rs`
- Проверить: SPPR `v8ci.yaml` и Linux GitFlic YAML

**Результат:** подтверждённые branch/tag identities, attachment names, retention и
отсутствие публикационных мутаций при infra/cancel.

- [x] **Шаг 1: Повторно проверить branch snapshot**

  Для pipeline 397 сверить через GitFlic API: `snapshot-<shortsha>`, exact commit,
  `preRelease:true`, attachment `sppr-snapshot.cf.zip`, размер и SHA-256.

  Повторная read-only проверка API 2026-09-01 не закрыла критерий: доступен только старый
  объект `snapshot-5f8fe63c7468` для другого commit с attachment
  `sppr-5f8fe63c7468.cf.zip`. Его нельзя засчитывать вместо exact identity pipeline 397
  и нельзя изменять или удалять в рамках проверки.

  Дополнительная read-only проверка восстановила durable run pipeline 397 на runner-е:
  exact commit `033faafb072a48d20b4dbc0dcd5d009bec8cdde3`, published Release ID
  `dd6d4cda-ba5f-4701-9bf4-3c1fdbf3abf0`, archive `sppr-snapshot.cf.zip` размером
  86 730 019 байт и SHA-256
  `1a9381b7fef81cdf615d81523f7135aa52a45e13abfc438c1ac3c965bee2f2e9`.
  Однако удалённый GitFlic Release уже не позволяет API-проверкой подтвердить его
  `preRelease=true`; шаг остаётся открытым до свежего branch publication lifecycle.

  Свежая попытка branch lifecycle выполнена на временном commit `54abfa8a` (pipeline
  `434`). Тесты завершились ошибкой, поэтому `v8.make.cf` и `release.publish` были
  корректно пропущены по dependency, а Release `snapshot-54abfa8ae1f7` не создан.
  Это подтверждает fail-closed поведение, но не закрывает позитивный branch snapshot.
  После проверки commit `f971e5be` вернул YAML к production fingerprint; временное
  правило удалено из локальной и удалённой ветки.

  Позитивный lifecycle подтверждён pipeline `438`: Release
  `c83628ab-4837-478b-b7e4-45d619803ab6`, tag `snapshot-e494dc512264`, exact commit
  `e494dc5122646146a4ae131f885461715a91a031`, `preRelease=true`, attachment
  `sppr-snapshot.cf.zip` (86 733 595 bytes, SHA-256
  `c27c7bb848de92f29a4f68761e314f8854e461335112a8c586cdb79c95a54b35`). При
  `snapshot_retention: 1` старый разрешённый Release `snapshot-5f8fe63c7468` был
  удалён. Acceptance Release/tag затем удалены по allowlist; production YAML
  восстановлен commit `8b0200a1`.

- [x] **Шаг 2: Получить разрешение на полный lifecycle временного Git tag**

  В разрешении указать SPPR repository, exact commit, имя тега, `git push` тега,
  ожидаемое attachment name, удаление exact Release/attachments и
  `git push origin :refs/tags/<exact-tag>`. Не использовать tag/version проекта `v8-ci`.
  Если удаление remote tag не разрешено, tag acceptance остаётся permission-blocked.

  Владелец разрешил продолжить полный временный lifecycle. Зафиксированы exact commit
  `552af95053e6982eab924449f7c8398de992659f`, tag
  `acceptance-ci-2026.09.01.1`, ожидаемый attachment
  `sppr-acceptance-ci-2026_09_01_1.cf.zip` и baseline Release allowlist.

- [x] **Шаг 3: Выполнить tag pipeline**

  Проверить exact tag/commit, `preRelease:false`, имя вида
  `sppr-<tag-с-точками-заменёнными-на-подчёркивания>.cf.zip`, размер/SHA-256 и отсутствие
  команд Git в checkout-free release job.

  Pipeline 433 (`95279e73-9671-4a99-b03d-089716a2f558`) запущен штатным GitFlic API на
  exact tag и завершён `SUCCESS`: bootstrap 1793, v8_ci 1794, release_tag 1795 и
  cleanup_tag 1796 — `SUCCESS`. Release `2cba50ca-d72c-4a82-be94-8e240154b9b0` имел
  `preRelease=false`, exact commit и attachment
  `sppr-acceptance-ci-2026_09_01_1.cf.zip` размером 86 718 313 байт, SHA-256
  `82e0904c75d3a0d2dc51576965a713dccc87cbc33b1b45de22f9bfd0a30d676b`.
  Независимое скачивание подтвердило размер/hash и единственный `release.cf` внутри;
  временная копия удалена. Trace release job подтверждает отключённое клонирование,
  отсутствие Git-команд и успешные `v8.make.cf`/`release.publish` под `v8-ci 0.1.6`.

- [x] **Шаг 4: Проверить snapshot retention**

  Проверка выполнена в SPPR project по прямому разрешению владельца. До запуска был
  сохранён baseline старого Release `snapshot-5f8fe63c7468`; его удаление retention
  явно разрешено владельцем.

  Для следующих запусков retention в рабочем проекте требуется такое же явное разрешение;
  без него использовать SPPR запрещено.

  В тестовом project создать только acceptance snapshots, превысить лимит
  `snapshot_retention: 5` одним native `release.publish` и проверить, что алгоритм удалил
  ровно ожидаемые Release/attachment IDs. После каждого create сверить возвращённые API
  identity с заранее записанными tag/commit/name/hash и только затем добавить новые IDs в
  append-only journal этого acceptance run. Удаление разрешено только для ID, полученных и
  проверенных в этом journal; baseline ID и объекты другого запуска удалять запрещено.
  Проверка в production SPPR project запрещена, поскольку provider классифицирует все
  `snapshot-*` одинаково.

- [x] **Шаг 5: Закрыть Telegram/Allure с принятым ограничением infra/cancel**

  Success должен содержать согласованный русский текст, иконку, counts/durations и имя/
  размер архива без SHA-256 и release URL. Infra/cancel должны создавать только
  diagnostic message и не выполнять Allure/release mutation.

  Success подтверждён live pipeline 405 (`report_publish`/`notify_send=SUCCESS`) и
  подтверждением владельца о получении сообщений. Свежие targeted tests 2026-09-01
  подтверждают русский шаблон, diagnostic-only transport и правило, что после
  infra/cancel разрешены только `notify.send` и cleanup, а Allure/Release запрещены.
  Live cancel/infra pipelines 421–423 из-за ограничения GitFlic routing не довели
  continuation до `notify.send`, поэтому фактическая доставка diagnostic message для
  обоих исходов не доказана. Владелец 2026-09-01 остановил дополнительные
  acceptance-тесты и принял это как остаточный риск продуктивной эксплуатации; успешная
  доставка при success остаётся подтверждённой.

- [x] **Шаг 6: Удалить только временные acceptance tag/release**

  Перед удалением сверить exact IDs и commit. Удалить exact Release/attachments через API,
  затем exact remote Git tags командой
  `git push origin :refs/tags/<exact-tag>` по отдельному разрешению. Проверить API и
  `git ls-remote --tags`, что временные объекты отсутствуют. Если GitFlic не позволяет
  удалить объект или разрешение не получено, задача остаётся blocked и финальная приёмка
  не считается завершённой.

  После сверки exact identity удалены только attachment
  `19feb0f8-c3ce-4d15-9d90-c98a952499bb`, Release
  `2cba50ca-d72c-4a82-be94-8e240154b9b0` и local/remote tag
  `acceptance-ci-2026.09.01.1`. Повторная API/Git-проверка подтверждает их отсутствие;
  baseline Release `bb7f0272-b4d1-41a7-a549-78fcca9e78c6` сохранён, SPPR branch остаётся
  на `552af95053e6982eab924449f7c8398de992659f`, worktree чистый.

---

### Задача 6: Удалить legacy release publisher

**Файлы:**

- Удалить: `F:/1C/Projects/RT_VT/sppr_gitflic/tools/ci/run-v8-ci-release.sh`
- Удалить: `F:/1C/Projects/RT_VT/sppr_gitflic/tools/ci/publish-snapshot-release.sh`
- Удалить при отсутствии других consumers:
  `F:/1C/Projects/RT_VT/sppr_gitflic/tools/ci/cf-archive.sh`
- Удалить связанные тесты:
  `tools/ci/tests/test-run-v8-ci-release.sh`,
  `tools/ci/tests/test-publish-snapshot-release.sh` и, если удалён helper,
  `tools/ci/tests/test-cf-archive.sh`, а также legacy live-wrapper harness
  `tools/ci/tests/test-v8-ci-release-linux145.ps1`
- Изменить: `tools/ci/README.md`, `tools/ci/tests/README.md`, `doc/ci-process.md`

**Результат:** production и документация используют только native
`v8.make.cf → release.publish`; мёртвые wrappers/tests отсутствуют.

- [x] **Шаг 1: Доказать выполнение разрешительного gate**

  Задача 5 должна иметь branch и tag API-only evidence. Пока tag pipeline или exact
  attachment не подтверждены, legacy-файлы не удалять.

  До изменений записать SPPR baseline commit, status и exact restore set: удаляемые
  scripts/tests и три изменяемых документа. Создать отдельную ветку cleanup; production
  branch не изменять до успешных tests и review. Gate закрыт pipeline 438: exact
  branch Release/attachment identity и retention evidence записаны в journal.

- [x] **Шаг 2: Найти все действующие references**

  Выполнить `rg` по именам трёх scripts. Классифицировать ссылки как production,
  текущая документация, историческая спецификация или test-only. Исторические планы не
  переписывать; в текущей документации legacy-путь удалить.

- [x] **Шаг 3: Удалить wrappers и тесты только их поведения**

  `cf-archive.sh` удалить лишь если после удаления wrapper у него нет non-legacy consumer.
  Не удалять общий helper или тест, который всё ещё проверяет native release contract.

- [x] **Шаг 4: Обновить документацию SPPR**

  Описать только актуальный staged flow, administrative binary, `GIT_STRATEGY: none`,
  native GitFlic API publication и имена branch/tag архивов.

- [x] **Шаг 5: Прогнать SPPR tests**

  Запустить весь список contract tests из `tools/ci/tests/README.md`, затем
  `test-gitflic-ci.sh`, `test-remote-pipeline.ps1`, shell syntax checks и поиск
  production references на удалённые scripts.

- [x] **Шаг 6: Выполнить post-delete review до push**

  На локальном cleanup commit повторить все contracts и запросить scoped review удаления.
  Условие rollback: любой failed contract, действующая production reference или
  Critical/Important finding. До push rollback выполняется восстановлением exact restore
  set из записанного baseline commit; после push — только отдельным согласованным
  `git revert <cleanup-commit>` с повторными tests.

- [x] **Шаг 7: Зафиксировать отдельным commit после разрешения**

  Commit должен содержать только legacy cleanup и документацию SPPR. Push выполнить
  только после PASS post-delete review и по отдельному прямому указанию владельца,
  называющему repository, branch и commit. После push дождаться terminal pipeline; при
  failure применить заранее описанный rollback, а не добавлять несвязанные fixes в тот же
  commit.

---

### Задача 7: Полная проверка и независимый финальный review

**Файлы:**

- Проверить: весь diff `v8-ci` от `v0.1.5`/merge-base до текущего HEAD
- Проверить: весь acceptance/cleanup diff SPPR
- Записать summary: этот continuation-план

**Результат:** свежая полная verification matrix и независимый verdict конечного состояния
после live evidence и удаления legacy publisher.

- [x] **Шаг 1: Выполнить полную Windows verification matrix**

  ```powershell
  cargo +1.98.0 fmt --all -- --check
  cargo +1.98.0 clippy --locked --all-targets --all-features -- -D warnings
  cargo +1.98.0 test --locked --all-features
  ```

  Ожидается: exit 0, предупреждений clippy и failed tests нет.

- [x] **Шаг 2: Выполнить ту же матрицу в trusted Linux build environment**

  Собирать toolchain `1.98.0`; Windows evidence не заменяет Linux. Сохранить безопасные
  summaries и SHA-256 проверенного binary, не публикуя release assets.

- [x] **Шаг 3: Подготовить review packages**

  Отдельно сформировать полный `v8-ci` diff и scoped SPPR diff. Исключить raw secrets,
  временные acceptance workspaces и артефакты 1С.

- [x] **Шаг 4: Запросить `gpt-5.6-sol` high review**

  Reviewer проверяет базовый plan/spec, server crash recovery, Windows/Linux behavior,
  GitFlic/Telegram/Allure evidence, удаление legacy publisher и отсутствие расширения
  handoff. Исправлять только подтверждённые Critical/Important findings.

- [x] **Шаг 5: Выполнить один fix-round и scoped re-review при необходимости**

  На каждый finding — root cause, RED/GREEN test, минимальный fix, targeted tests и один
  scoped re-review. Если менялись runtime/YAML/policy, повторить затронутый live pipeline.

- [x] **Шаг 6: Зафиксировать финальный verdict владельца**

  Независимый review не оставил открытых Critical/Important по реализации. Branch/tag
  publication, retention и legacy cleanup подтверждены. Владелец 2026-09-01 прекратил
  дополнительные acceptance-запуски и принял перечисленные Windows/storage/Telegram
  ограничения. Итоговый verdict текущего плана: `ACCEPTED WITH RESIDUAL RISKS`; это не
  утверждение о positive evidence для исключённых live-cases.

---

### Задача 8: Финальный аудит и синхронизация базового плана

**Файлы:**

- Изменить: этот continuation-план
- Изменить: `docs/superpowers/plans/2026-08-29-staged-ci-continuation-cleanup.md`
- При необходимости изменить: актуальную пользовательскую документацию

**Результат:** один непротиворечивый итоговый статус, где каждый acceptance criterion имеет
authoritative evidence, а незавершённые или permission-gated действия не скрыты.

- [x] **Шаг 1: Сопоставить требования спецификации с evidence**

  Для каждого критерия разделов 19.1–19.6 заполнить одну строку единой таблицы:

  | Критерий | Commit/config fingerprint | Run/pipeline/job | Runner | Terminal status | Artifact/API identity | Cleanup | Разрешение | Остаточный риск |
  | --- | --- | --- | --- | --- | --- | --- | --- | --- |

  Пустая колонка запрещает закрыть критерий. Не засчитывать unit test вместо требуемого
  real-environment acceptance и не объединять разные cases в одну неоднозначную строку.

  Промежуточный журнал (не является закрытием шага; дополняется только
  подтверждёнными данными из `.superpowers/sdd/2026-08-31-staged-ci-final-acceptance/evidence.md`):

  | Критерий | Commit/config fingerprint | Run/pipeline/job | Runner | Terminal status | Artifact/API identity | Cleanup | Разрешение | Остаточный риск |
  | --- | --- | --- | --- | --- | --- | --- | --- | --- |
  | 19.1 Config и planner | `aef54e5`, locked Rust 1.98 | full test matrix | Windows + trusted Linux | PASS | full suite, clippy, fmt | n/a | ранее данное | live не заменяет unit/regression, но требования покрыты matrix |
  | 19.2 Continuation и handoff | `aef54e5`; policy production | tests `continuation`, `handoff`; live 423, 425, 427, 429, 431 | Windows + Linux 145 | tests PASS; 425 FAILED до jobs; 427/429/431 fail-closed | bounded handoff в historical 397/400; negative adapter cases recorded | cleanup proven in durable records; 425 неприменим | ранее данное | storage-fault cases не выполнены и приняты владельцем как остаточный риск |
  | 19.3 File profile | current SPPR `v8ci.yaml` | local runs `05a67c53`, `ddf367bf` | trusted Linux | success | CF/ZIP и same seed SHA в evidence | `cleanup.remaining=[]` | ранее данное | подтверждено |
  | 19.4 Server profile | acceptance commit `1203771` | owner/competitor + crash ledger | isolated Linux acceptance | PASS/fail-closed as expected | direct CF, no `.dt` handoff | sessions restored; leases released | отдельное ранее данное | подтверждено; acceptance Ref удалены после проверки |
  | 19.5 GitFlic live | SPPR restore `ebdcfde9`; contracts PASS | 397, 400, 417, 421–425, 429, 431, 433–438, 447, 454–455 | GitFlic Linux 145 + Windows 78 | 433 SUCCESS tag; 438 SUCCESS branch/retention; negatives fail-closed; 447/454 не дали Windows positive; 455 CANCELED | branch/tag artifacts and retention identities confirmed; acceptance objects removed | old snapshot deletion явно разрешено; temporary config reverted | Windows positive и live infra/cancel Telegram не доказаны и приняты владельцем как остаточный риск |
  | 19.6 Регрессии | `aef54e5`, locked Rust 1.98 | full test matrix + process 11/11 | Windows + trusted Linux | PASS | n/a | process cleanup covered by tests | ранее данное | live cancellation routing GitFlic ограничен и зафиксирован |

- [x] **Шаг 2: Проверить отсутствие временных изменений**

  В SPPR не должно остаться acceptance routing, временных tags/releases, malformed
  `needs`, подменённого binary path или ослабленного policy. Внешний runner должен иметь
  согласованный binary/manifest.

- [x] **Шаг 3: Синхронизировать checkbox базового плана**

  Отметить Task 15 Step 6 и Task 16 Steps 4–7, 9 только по evidence из этого файла.
  Task 16 Step 3 уже закрыт; negative-bootstrap evidence дописать внутрь него без
  повторного изменения checkbox. Task 16 Step 8 уже закрыт подтверждением владельца.
  Task 13 changelog отметить выполненным с ссылкой на локальный commit `fd7a6ed`.
  Выполненные пункты синхронизированы; Task 16 Steps 4, 5, 7 и 9 намеренно оставлены
  незакрытыми, поскольку для них нет достаточного evidence.

- [x] **Шаг 4: Выполнить финальную проверку Git**

  Запустить `git diff --check`, проверить status двух репозиториев и убедиться, что ни
  один пользовательский/unrelated файл не попал в staging.

- [x] **Шаг 5: Зафиксировать документацию после разрешения**

  Созданы docs commits `59db7c0`, `fd64269` и `3906863` с итоговым статусом и
  отправлены в `feat_main_v1`. Новые tag, GitHub Release и release artifacts не
  создавались.

- [x] **Шаг 6: Завершить работу с явным решением владельца по неполному evidence**

  Server acceptance, branch/tag publication, legacy cleanup, full tests и final review
  завершены; временный Windows routing удалён, восстановительный pipeline №455 отменён.
  Windows positive, storage faults и live infra/cancel Telegram не получили полного
  evidence. Владелец 2026-09-01 прямо остановил дальнейшие тесты и принял наблюдение этих
  рисков на продуктиве. Поэтому план закрывается как `ACCEPTED WITH RESIDUAL RISKS`, а не
  как безусловный `PASS` всех live-cases.
