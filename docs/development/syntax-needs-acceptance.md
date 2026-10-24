# Проверка syntax и зависимостей этапов

Продуктовый кандидат: `1924497` (исправления итогового ревью).
Кандидат с дополнительными acceptance tests: `9c630d3`.
Ветка: `feature/10_syntax_parallel_stage`, версия `0.1.16`.
Изменений v8-runner и соседних проектов нет; публикация релиза не выполнялась.

## Автоматические проверки

Полные журналы находятся в локальном каталоге
`.superpowers/sdd/2026-10-24-syntax-and-pipeline-needs/`.

| Проверка | Результат | Журнал |
| --- | --- | --- |
| `cargo fmt --check` | PASS | выполнено вместе с Clippy |
| `cargo clippy --locked --all-targets --all-features -- -D warnings` | PASS | `final-clippy.log` |
| `cargo test --locked --all-targets --all-features` | PASS; четыре явно ignored теста | `final-all-features.log` |
| Дополнительный полный `cargo test --locked --test e2e_cli` после добавления отмены | 37 PASS | `final-e2e-cli.log` |
| `cargo test --locked --test graph_pipeline` | 9 PASS | `review-fixes-suites.log` |
| GUI Release, `Category!=Packaging&Category!=Workstation` | 689 PASS | `task10-gui-all.log` |
| Реальный CLI из редактора GUI: последовательная и параллельная схема | PASS на debug и опубликованном release companion | `task9-summary-workflow-green.log`, `final-packaging.log` |
| `dotnet build gui/V8Ci.Gui.sln -c Release` | PASS, 0 warnings/errors | `final-gui-build.log` |

Docker integration запускался с `desktop-linux` и существующим локальным образом
`registry.gitflic.ru/project/rt-vt/onec-images/sppr-ci@sha256:f8881fa760c59cbd5a5737aaf59e14d845b3436bf683b8320572a37d7f374162`.
Это проверка инфраструктуры Docker, а не полная матрица реальной syntax-проверки 1С.

Четыре ignored проверки: `installed_docker_reads_operation_snapshot`,
`docker_prepare_real_project_inventory`, `windows_native_temporary_creation_differential`,
`repeated_run_updates_preserve_failure_evidence`. Другие opt-in тесты без необходимых
переменных могут завершаться ранним выходом; зелёный suite не означает, что они
выполняли реальные операции 1С.

## Что подтверждают сценарии

- `cli_graph_through_va_then_continue_syntax_and_report`: сегмент до VA не запускает
  независимый syntax; продолжение использует замороженные исключения после изменения
  исходного файла и удаления runner-конфигурации. Push, YAxUnit, VA и syntax выполняются
  по одному разу, общий dry-run Allure содержит три результата.
- `cli_graph_cancel_resume_keeps_barriers` (Windows): отмена активного syntax через
  Ctrl-Break сохраняется в handoff; продолжение до cleanup возвращает 130, не повторяет
  syntax, не запускает зависимый YAxUnit и завершает cleanup. Сохранность незакрытого
  серверного барьера проверяется отдельно в managed RunStore/continuation tests.
- Управляемые задержки доказывают пересечение независимых веток и общий лимит 1/2/4
  вместе с VA groups. Завершённый VA освобождает зависимый syntax, пока независимый
  YAxUnit ещё выполняется.
- Production file lifecycle проверяет prepare, независимые consumers, общий report,
  cleanup и managed reopen. Server provider tests проверяют отдельные назначения,
  единственный shared prepared dump, leases, retry и запрет unsafe cleanup.
- HTTP stub подтверждает один upload/report для syntax, YAxUnit и двух VA groups;
  выбор последней попытки исключает дубли и старый успешный результат после infra.
- Полное окно GUI отрисовано на 1024/1366 с раскрытым и свёрнутым VA. Граф содержит
  report, notify и cleanup, окружающий интерфейс сохранён. Изображения:
  `renders/g8-run-1024.png`, `renders/g8-run-1366.png`,
  `renders/g8-expanded-1024.png`, `renders/g8-expanded-1366.png`.

## Итоговое ревью sol high

Свежий агент `gpt-6.1-sol`, reasoning `high`, проверил диапазон `a74d0bc..8c192a7`.
Найдено три P2; все приняты и исправлены в `1924497`:

| Замечание | Проверка исправления |
| --- | --- |
| Legacy syntax retry удерживал lease серверной базы | `legacy_server_syntax_retry_releases_previous_consumer_lease`: без исправления вторая попытка падает; после исправления runner вызывается дважды с новой материализацией |
| Legacy syntax infra блокировал общий отчёт | `legacy_syntax_infra_still_produces_aggregate_report`, RED → GREEN |
| VA barrier ожидал независимый YAxUnit | `va_barrier_releases_syntax_while_independent_yaxunit_is_running`, RED → GREEN |

Журналы воспроизведения: `review-server-retry-red.log`,
`review-legacy-report-red.log`, `review-va-barrier-red.log`.
После исправлений совместный прогон: библиотека 94 PASS + 3 ignored,
CLI 36 PASS, граф 9 PASS; затем полные проверки из таблицы выше.
Повторное ревью не подменяет эти проверки и не заявляется выполненным.

## Решения при реализации

1. Служебные файлы и журнал ведутся PowerShell, поскольку skill helpers требуют
   отсутствующий bash. Цена ошибки: неполная запись шага; команды и commits
   дополнительно приведены в evidence.
2. Runner syntax принимает `EffectiveConfigGuard`, как существующие push/test.
   Это сохраняет владение private config; цена ошибки — преждевременная очистка,
   покрытая runner/executor tests.
3. Содержимое исключений и SHA сохраняются в private canonical snapshot;
   дополнительный managed input не публикуется как результат. Цена ошибки —
   неверные исключения при продолжении; проверены подмена, fingerprint и handoff.
4. Полный production graph lifecycle проверялся после scheduler, а не объявлялся
   покрытым одними provider tests. Реальный server lifecycle остаётся ограничением.
5. Синтетический runner config использует DESIGNER без `providers.syntax`, который
   runner отвергает. Минимальный source declaration указывает внутрь private
   attempt, не загружается. Цена ошибки — выбор другого provider; проверен реальный
   Configurator контракт.
6. GUI граф — code-only UserControl, без дополнительной библиотеки. Snapshot
   продолжения хранит только нужную platform discovery из runner layers. Цена
   ошибки — регрессии представления/поиска платформы; проверены GUI tests и
   продолжение без исходного runner config.
7. Рабочая ветка сохраняется по исходному запросу; merge/push не выполняются.
   Локальные журналы и renders оставлены для проверки результатов, поэтому
   служебный каталог задачи не удаляется автоматически.

Отложенных minor замечаний итогового ревью нет.

## Реальная 1С и ограничения

Подтверждённый runner: 0.11.2, без изменений, исходники
`f8370b6ef2eba3f3af29871e0ab45a1058652616`; Windows 1С 8.5.1.1522.
Отдельная probe-база: clean / настоящая синтаксическая ошибка / tool failure;
runner exits 0/3/3. Проверена работа syntax executor с готовой базой без EDT sources.
Контракт и особенности полного `/Out` описаны в `syntax-runner-contract.md`.

Полная live EDT prepare → syntax матрица пока **не проверена**: переменные
`V8_CI_ACCEPTANCE_EDT_PROJECT`, `V8_CI_ACCEPTANCE_XML_PROJECT`,
`V8_CI_ACCEPTANCE_SEED`, `V8_CI_ACCEPTANCE_IMAGE` не заданы.
Команда `cargo test --locked --features live-1c --test live_file_acceptance -- --nocapture --test-threads=1`
скомпилировалась и сообщила о пропуске live сценариев (`task10-live-matrix.log`).
Для нового syntax-сценария также нужен относительный путь
`V8_CI_ACCEPTANCE_SYNTAX_MODULE`; требования описаны в `docs/development.md`.
Host/file, docker/file и полный production server graph lifecycle не считаются
проверенными реальной 1С. Доступ к production вместо тестового контура не использовался.

Разрешённый тестовый Allure endpoint не задан: **live общая публикация не проверена**.
Есть HTTP contract stub и production dry-run; они не выдаются за live publication.

## Локальный релиз

Стандартный `./build-release.ps1` запущен без OutputDirectory после подтверждения
Docker Linux Engine и завершился с exit 0 (`final-build-release.log`).
Проверены непустые файлы и совпадение каждой `.sha256` с `Get-FileHash`:

| Файл относительно `build/release` | Размер | SHA-256 |
| --- | ---: | --- |
| `windows/v8-ci.exe` | 13249024 | `25c5b3a5a5ef429533670ecd51b152382690716a20e9350e2441443344a4f7f4` |
| `windows/v8-ci_gui.exe` | 158826198 | `6a6a7104523e4be3a16b854a6a8b17ee888a1fabfae11924cb477a710a48d198` |
| `linux/gnu/v8-ci` | 14980192 | `415a74139af89fabd4ee8c2b110fc20d879fefeda9d8ffaec1cdf2bbe7bc64aa` |
| `linux/musl/v8-ci` | 14650832 | `c7aafe5ad5763c54a95d0fd8fe4dce83c23ca7c3297ed14ab51133c178e3b06b` |

ZIP `build/release/v8_ci_v0_1_16.zip` содержит все четыре бинарника.
Опубликованный CLI возвращает `v8-ci 0.1.16`.
`V8CI_GUI_PUBLISH_DIR=build/release/windows` +
`dotnet test gui/V8Ci.Gui.sln -c Release --no-build --filter 'Category=Packaging'`:
5/5 PASS, включая новый сценарий редактора GUI → реальный CLI → оба графа.
Нативный smoke test `FullyQualifiedName~NativePublishTests`: 1/1 PASS;
запущен именно `build/release/windows/v8-ci_gui.exe`, создано окно
`v8-ci 0.1.16`, проверены bundled runtime и UI Automation. Тест завершил только
собственный процесс GUI. Журналы: `final-packaging.log`, `final-native-gui.log`,
`native-release-6da8966127bc41df842829f12f9a8f8b/native-publish.json`.

После сборки менялись только acceptance-документ и статус плана; продуктовый
кандидат и четыре принятых бинарника соответствуют исходникам `1924497`.
Ограничения live окружения выше сохраняются; релиз остаётся локальным.
