# Сборка CFE и публикация релизов Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal.** Выпустить CF, CFE или оба вида файлов с SHA-256 в одном релизе GitLab или GitFlic.

**Architecture.** План связывает `release.publish` с выбранными сборщиками. Проект фиксирует список расширений при запуске, сборщик сохраняет полный комплект в каталоге запуска, адаптер публикации сверяет этот комплект с состоянием своего реестра.

**Tech Stack.** Rust, serde, существующий v8-runner 0.11.2+, Designer и ibcmd, GitLab и GitFlic, C#/.NET GUI.

**Spec.** [Сборка CFE и публикация в релизах GitLab и GitFlic](../specs/2026-11-25-make-cfe-release-design.md)

## Общие условия

- Ветка `feature/13_make_cfe_release`. Все изменения по задаче идут в неё.
- `extensions` задаётся на шаге `v8.make.cfe` в schema v2. Отсутствующее поле выбирает все записи `EXTENSION` эффективного `source-set`. Явный пустой список ошибочен.
- Поддерживаются Designer и EDT, локальное выполнение и Docker, подготовленные файловые и серверные ИБ, автономная сборка во временной файловой ИБ.
- Сохранить имена CF, правила тегов и версий пакетов, старые планы schema v1 и чтение `ReleaseArchive` / `results/release.cf`.
- Handoff остаётся ограниченным по объёму. Бинарники остаются в управляемом каталоге того же runner. Окончательная проверка включает стандартную сборку `build-release.ps1`.

## Карта файлов

| Зона | Файлы и ответственность |
|---|---|
| Конфигурация и план | `src/config/{model,validate,snapshot}.rs`, `src/domain/{step,plan,selection}.rs`, `src/planner.rs` и `src/planner/selection.rs` описывают шаг, параметры и зависимости |
| Исходники и сборка | `src/runner/effective.rs`, новый `src/steps/make_cfe.rs`, `src/steps/make_cf.rs`, `src/infobase/{mod,server}.rs` и `src/composition.rs` определяют выбор, команды и результат сборки |
| Состояние и публикация | `src/run_store.rs`, `src/lib.rs`, `src/continuation/handoff.rs`, `src/integrations/{mod,gitlab,gitflic}.rs` восстанавливают состояние и публикуют комплект |
| Интерфейс | `gui/V8Ci.Gui/Configuration/{PipelineEditor,FieldValidation}.cs`, `gui/V8Ci.Gui/Execution/{CliPlan,CommandBuilder}.cs`, `src/integrations/telegram.rs`, `docs/{configuration,architecture}.md` представляют новый шаг |

## На что обратить внимание при ревью

- Правильно обработать `Колонтитулы`, ASCII-имена с разным регистром и совпадающие после преобразования имена файлов. Проверка в задаче 2.
- Успешный первый экспорт и сбой второго не должны открывать неполный комплект для публикации. Проверка в задаче 2.
- После разрыва процесса `Succeeded` сам по себе не подтверждает артефакт. Проверка в задаче 3.
- Ответ реестра о дубликате может относиться к другим байтам, а отсутствующая ссылка может быть результатом прерванной записи. Проверки в задачах 4 и 5.
- Ссылка на удаляемую версию может находиться в обычном релизе или на следующей странице списка. Проверка в задаче 5.

### Task 1: Добавить шаг и зависимости в схему и граф

**Файлы.** `src/config/{model,validate,snapshot}.rs`, `src/domain/{step,plan,selection}.rs`, `src/planner.rs`, `src/planner/selection.rs`, `tests/{config,planner}.rs`.

**Интерфейс.** `StepKind::MakeCfe`, `ArtifactKind::CfeArtifacts`. Параметр `extensions: Option<Vec<String>>` передаётся из YAML в payload шага и сериализуется для продолжения.

- [ ] Добавить проверки `make_cfe_options_are_scoped_to_schema_v2_step` и `release_requires_all_declared_builders`. Короткие `[make.cf, publish]`, `[make.cfe, publish]`, `[make.cf, make.cfe, publish, cleanup]` и одиночный `make.cfe` валидны. `[publish]`, `[make.cf, publish, make.cfe]`, подготовка после сборки, `extensions: []`, `extensions: [Колонтитулы, Колонтитулы]` и поле `extensions` на другом шаге дают ошибку. Проверить legacy fixture с `ReleaseArchive`.
- [ ] Выполнить `cargo test --test config make_cfe` и `cargo test --test planner release_requires_all_declared_builders`. Новая конфигурация пока отклоняется.
- [ ] Пропустить короткие релизные графы через оба уровня валидации. Добавлять зависимость от базы при предшествующем `v8.prepare` и от выбранных тестов, если они есть. Указать зависимости публикации от CF и CFE в исходном плане. Выбор публикации без нужного сборщика отклоняется, продолжение может удовлетворить зависимость предыдущим успешным шагом. Если два сборщика читают подготовленную ИБ, упорядочить их ресурсом или порядком объявления без передачи артефакта одного шага другому.
- [ ] Выполнить `cargo test --test config --test planner`. Все проверки конфигурации и плана проходят.
- [ ] Сделать коммит `feat: plan configuration extension builds`.

### Task 2: Выбрать расширения и собрать проверяемый комплект

**Файлы.** `src/runner/effective.rs`, `src/steps/{mod,make_cf,make_cfe}.rs`, `src/infobase/{mod,server}.rs`, `src/composition.rs`, `src/composition/graph.rs`, `tests/runner_contract.rs`.

**Интерфейс.** `ProjectSourceLayout::select_extensions(&self, names: Option<&[String]>) -> Result<Vec<String>, EffectiveConfigError>`. `CfeArtifact` содержит `extension: String`, `metadata: ArtifactMetadata` и `checksum: ArtifactMetadata`. `CfeManifest` содержит версию формата и `artifacts: Vec<CfeArtifact>`, отсортированные по имени расширения.

- [ ] Добавить проверки `selects_effective_extension_names`, `cfe_export_uses_assigned_infobase` и `cfe_manifest_is_absent_after_second_export_fails`. Фикстура включает `Колонтитулы` и `YAXUNIT`, override локального слоя, неизвестное имя и дубликат. Моки проверяют точное имя в аргументе платформы, новую базу без профильных credentials и готовую базу с назначенными credentials. Проверить одинаковый таймаут для всего шага, отмену, отсутствие выбранного расширения в ИБ и невозможность опубликовать первую пару после сбоя второй.
- [ ] Выполнить `cargo test --lib cfe` и `cargo test --test runner_contract cfe`. Новые проверки сборки пока не проходят.
- [ ] Читать `source-set` из существующего merge слоёв. В v8-runner 0.11.2 загрузка использует `source_set.name` как имя расширения. Зафиксировать выбранные имена в управляемом состоянии до запуска подготовки, чтобы при продолжении не читать изменённый checkout.
- [ ] Использовать существующие запуск и диагностику платформы. Для подготовленной серверной ИБ расширить Designer export аргументами `/DumpCfg <путь.cfe> -Extension <имя>`. Для файловой ИБ использовать `ibcmd infobase config save` с `--extension <имя>`, существующими mapped `--data`/`--db-path` и режимом рабочей конфигурации. Для автономного запуска создать файловую ИБ текущего запуска, построить effective config, выполнить существующий `v8-runner push` один раз и выгрузить комплект той же файловой командой. Сохранить общий дедлайн и не менять цепочку команд CF.
- [ ] Реализовать `release_cfe_name(extension: &str) -> String`. Формировать `cfe-<stem>-<hash>.cfe`, где `stem` состоит из строчных ASCII-букв, цифр и дефиса, ограничен 32 символами и принимает `extension` при пустом результате. `hash` — первые 16 строчных hex-символов SHA-256 точного UTF-8 имени. Проверять уникальность итоговых имён перед выгрузкой. Русское имя остаётся в метаданных и тексте ссылок. Содержимое SHA-256 использует имя скачиваемого файла.
- [ ] Писать CFE и SHA-256 в staging, регистрировать пары в `results/cfe/` и завершать комплект ссылкой на зарегистрированный `results/cfe/manifest.json`. При повторе использовать только манифест завершённого шага. Проверить, что таймаут или остановка до регистрации манифеста оставляет выпуск недоступным.
- [ ] Выполнить `cargo test --lib cfe` и `cargo test --test runner_contract`. Сборка и старые команды runner проходят.
- [ ] Сделать коммит `feat: build configuration extension artifacts`.

### Task 3: Восстановить артефакты и передать комплект публикации

**Файлы.** `src/composition.rs`, `src/lib.rs`, `src/run_store.rs`, `src/continuation/handoff.rs`, `src/integrations/mod.rs`, `tests/{handoff,release_and_integrations}.rs`.

**Интерфейс.** `restore_cfe_artifacts(store: &RunStore, expected_extensions: &[String]) -> Result<CfeManifest, MakeCfeError>`; `ReleaseRequest::files` включает пары CF и CFE, а `ReleaseFile` дополнительно хранит отображаемое имя для CFE.

- [ ] Добавить `continue_restores_cfe_release_inputs_from_durable_state` и `continue_rejects_missing_or_changed_cfe_after_success`. Новый процесс читает артефакты того же запуска, включая опубликованную пару CF в смешанном варианте. Удалённый манифест, подмена бинарника, имя из чужого пути и повреждённая контрольная сумма завершаются до обращения к провайдеру. В переносимом архиве отсутствуют CFE, CF и их бинарные комплекты.
- [ ] Выполнить `cargo test --test handoff cfe`. Восстановление ещё отсутствует.
- [ ] Подключить восстановление по зарегистрированным путям и SHA-256, с точным совпадением имён из замороженного списка. Учитывать результат `v8.make.cfe` как завершение с артефактом. Состав запроса определять зависимостями плана. Стабильно сортировать CF и CFE для расчёта SHA-256 записи о намерении публикации, учитывать провайдера и идентичность релиза. Сохранить совместимый хеш намерения для старых продолжаемых выпусков только с CF.
- [ ] Выполнить `cargo test --test handoff --test release_and_integrations`. Сохранённые CF-планы и новый сценарий продолжения проходят.
- [ ] Сделать коммит `feat: restore CFE release inputs across CI jobs`.

### Task 4: Публиковать комплект через GitLab

**Файлы.** `src/integrations/{mod,gitlab}.rs`, `tests/release_and_integrations.rs`.

**Интерфейс.** В общем модуле `ReleasePackageManifest::from_request(&ReleaseRequest) -> Result<ReleasePackageManifest, IntegrationError>` формирует канонический список пар с basename, текстом ссылки, размером и SHA-256 файла. Адаптеры используют один формат проверенных данных. Старый GitLab CF-релиз распознаётся по уже существующим каноническим ссылкам и файлам.

- [ ] Добавить `gitlab_cfe_release_reconciles_partial_upload_and_links` и `gitlab_cfe_release_conflict_does_not_write`. Моки покрывают CFE-only, смешанный выпуск, прежний CF-only, кириллическую подпись и ASCII basename, постороннюю ручную ссылку, повтор при запрете дубликатов, чужой commit, лишний файл и отличающийся SHA-256.
- [ ] Выполнить `cargo test --test release_and_integrations gitlab_cfe`. Новый контракт ещё не выполняется.
- [ ] Сверять тег, релиз и существующую версию Generic Package до PUT. Определять ожидаемый состав управляемой частью описания релиза с версией формата и каноническим списком. Добавлять её при создании релиза, сохраняя прежний текст. Для старого CF-релиза использовать существующие ссылки и одну проверяемую пару. Ссылки вне управляемого комплекта сохранять. При частичной загрузке без релиза проверять, что существующие файлы составляют проверенное подмножество запрошенного.
- [ ] Сравнивать достоверные размер и SHA-256 реестра. При отсутствии SHA-256 вычислять его потоково по скачанному файлу через аутентифицированный клиент с дедлайном, ограничением ожидаемым размером и проверкой origin. Загружать недостающее. На конфликте или неоднозначном ответе повторно прочитать файл и принять только совпадение. После загрузки сверить полный набор, затем создать или дополнить ссылки, используя исходные имена в подписях.
- [ ] Выполнить `cargo test --test release_and_integrations gitlab`. Сетевой dry-run сохраняет evidence и обходится без запросов записи. Сценарии snapshot и TLS проходят.
- [ ] Сделать коммит `feat: publish CFE artifacts in GitLab releases`.

### Task 5: Публиковать комплект через GitFlic и расширить очистку snapshots

**Файлы.** `src/integrations/gitflic.rs`, `tests/release_and_integrations.rs`.

**Интерфейс.** `SnapshotPackageCandidate` хранит полный ожидаемый набор basename вместо одного `cf_name`. Канонический блок нового состава читается отдельно от старой секции `CF artifacts:` и старых релизов с вложениями.

- [ ] Добавить `gitflic_cfe_release_reconciles_content_and_preserves_legacy_cf` и `gitflic_cfe_retention_validates_exact_package_version`. Моки покрывают отсутствие второго файла, конфликт PUT с другими байтами, прежний CF-only, CFE-only, смешанный набор, дубликат в реестре, испорченную управляемую секцию, ссылку в сохраняемом релизе на поздней странице и уже удалённую версию после аварии. Проверить остановку на втором кандидате после успешной очистки первого.
- [ ] Выполнить `cargo test --test release_and_integrations gitflic_cfe`. Новый комплект пока отклоняется.
- [ ] Сверять байты и состав через существующий реестр соответствующей версии пакета. Использовать тот же алгоритм проверенного подмножества и дозагрузки, что зафиксирован для GitLab, с GitFlic URL и авторизацией. Добавить версионированный управляемый блок и канонические ссылки в описание для комплектов с CFE. Для CF-only сохранить прежнее описание и валидацию имени. Повтор с готовым релизом сверяет управляемый состав и фактические байты.
- [ ] Для очистки разбирать новые ссылки по их каноническому URL и basename. Сверять релиз, проект, tag/commit, package version, уникальность и точное множество файлов. Сохранить поиск ссылок в остающихся релизах до удаления, текущий порядок удаления и безопасный повтор после 404. Повреждённый управляемый блок должен завершаться ошибкой до удаления соответствующего кандидата.
- [ ] Выполнить `cargo test --test release_and_integrations gitflic`. Все тесты публикации и очистки GitFlic проходят.
- [ ] Сделать коммит `feat: publish and retain CFE packages in GitFlic`.

### Task 6: Подключить GUI и проверить рабочие сценарии

**Файлы.** `gui/V8Ci.Gui/Configuration/{PipelineEditor,FieldValidation}.cs`, `gui/V8Ci.Gui/Execution/{CliPlan,CommandBuilder}.cs`, существующие редактор шага и тесты `gui/V8Ci.Gui.Tests`, `src/integrations/telegram.rs`, `docs/{configuration,architecture}.md`.

- [ ] Добавить проверку редактора `MakeCfeRoundTripsExtensionNamesAndTimeout`. После редактирования и повторного открытия сохраняются `extensions: [Колонтитулы]` и `timeout: 6m`. Очистка поля в GUI убирает ключ для выбора всех расширений. Граф показывает оба сборщика, если они нужны публикации.
- [ ] Запустить `dotnet test gui/V8Ci.Gui.sln -c Release --filter FullyQualifiedName~MakeCfe`. Проверка пока не проходит.
- [ ] Добавить шаг, подпись «Сборка CFE», поле списка и поддерживаемые параметры шага. Согласовать распознавание build scope и показ зависимостей с CLI. Документировать короткий и смешанный конвейеры, фазу передачи handoff, настройку GitLab и GitFlic, нестандартное имя скачивания и проверку SHA-256.
- [ ] Выполнить `cargo fmt --check`, `cargo test --workspace` и `dotnet test gui/V8Ci.Gui.sln -c Release --filter 'Category!=Packaging&Category!=Workstation'`. Все выбранные проверки проходят.
- [ ] На тестовых проектах проверить матрицу сборки. Designer и EDT проверяются без подготовки, файловая и серверная база проверяются через `v8.prepare`, хотя бы один сценарий работает в Docker. Пример `v8_ci_gitlab` использует имя `Колонтитулы`: явный список даёт одну пару, отсутствие поля даёт пары для `Колонтитулы` и `YAXUNIT`. Для короткого staged-варианта использовать границы задач под реальный граф.
- [ ] Проверить скачивание файлов и SHA-256 в тестовом GitLab и GitFlic с составами CF, CFE и CF+CFE. Возобновить выпуск в новом процессе на том же runner. Если доступ к тестовому провайдеру отсутствует, зафиксировать, какая живая проверка не подтверждена, и сохранить результаты автотестов протокола.
- [ ] Из корня выполнить `.\build-release.ps1` с работающим Docker. Убедиться, что в `build/release` есть два Windows EXE, GNU и musl бинарники, SHA-256 и ZIP версии из `Cargo.toml`. Сверить контрольные суммы, вывести версии Windows-бинарников и выполнить Packaging-проверки опубликованного комплекта по `.github/workflows/windows-gui.yml`. При блокировке EXE сообщить, какой файл занят, сохранив запущенное приложение.
- [ ] Сделать коммит `feat: expose CFE release builds in GUI and docs`.
