# GitFlic Snapshot Package Retention Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Удалять CF-пакет одновременно с соответствующим старым snapshot-релизом, чтобы Package Registry не заполнялся оставшимися версиями.

**Architecture:** Дополнить существующий `GitFlicPublisher::apply_retention`. Решение о сохраняемых N snapshot-релизах остаётся прежним. Перед удалением версии проверяется её принадлежность удаляемому релизу и отсутствие ссылок от всех сохраняемых релизов; версия удаляется и проверяется раньше записи релиза, чтобы повтор после сбоя мог завершить очистку.

**Tech Stack:** Rust 2024 / Rust 1.98; существующие reqwest, serde, tokio, url; существующий scripted HTTP server в интеграционных тестах. Новые зависимости не нужны.

**Spec:** `docs/superpowers/specs/2026-11-19-gitflic-snapshot-package-retention-design.md`

## Global Constraints

- Репозиторий `F:/1C/Projects/v8-ci`, ветка `fix/16_gitflic_snapshot_retention`, база задачи `093caa8`.
- Выбран первый подход: удаление версии только вместе с выбранным к удалению snapshot-релизом. Пакеты без релизов отдельно не обходить.
- Существующая настройка `snapshot_retention` сохраняется, по умолчанию 5; новых настроек не добавлять.
- Сохраняются текущий snapshot, остальные оставляемые snapshot-релизы и все обычные релизы; GitLab, Merilo и чужие пакеты не затрагиваются.
- API-запросы выполнять через существующий bounded client, с cancellation/deadline и токеном API. Не передавать токен по ссылке из описания; не заменять API-токен транспортным токеном реестра.
- Операции реестра ограничены текущим проектом и одной проверенной версией; удаление пакета целиком запрещено.
- Новое поле результата совместимо с прежним JSON (`serde(default)`).
- Проверка на настоящем GitFlic, push, новая публикация v8-ci и серверная установка требуют отдельного запроса; в этот план не включены.
- После изменения приложения собрать штатный комплект через `.\build-release.ps1` согласно `AGENTS.md`. Не останавливать приложение при блокировке EXE.

## Review Focus

- Сохраняемый обычный релиз ссылается на пакет удаляемого snapshot: ошибка до первого удаления; интеграционный тест `gitflic_snapshot_retention_rejects_shared_package_before_writes`.
- Пакет удалён, запись релиза осталась после сбоя: повтор завершает очистку, счётчик удалённых версий равен нулю; тест `gitflic_snapshot_retention_resumes_after_package_was_deleted`.
- Правильное имя пакета встречается на второй странице API: выбирается только свой Generic-пакет; тест `gitflic_snapshot_retention_follows_package_pagination`.
- Описание или содержимое версии не соответствует контракту либо ведёт на другой origin/project: никаких удалений; тест `gitflic_snapshot_retention_rejects_foreign_or_malformed_contract`.
- Старый релиз содержит только вложения: сохраняется прежняя очистка без удаления пакета; существующий тест `gitflic_snapshot_retention_deletes_releases_and_stale_tags`.

---

### Task 1: Очистка версии пакета в существующем GitFlic retention

**Files:**
- Modify: `src/integrations/gitflic.rs` — принадлежность пакета, bounded API-операции, защита сохраняемых релизов, порядок удаления.
- Modify: `src/integrations/mod.rs` — поле результата очистки.
- Test: `tests/release_and_integrations.rs` — протокол запросов, сохранность чужих/актуальных версий и совместимость.

**Interfaces:**
- Использовать существующие `RemoteRelease`, `ReleaseIdentity::package_version`, `GitFlicPublisher::list_releases`, `BoundedHttpClient` и `IntegrationError`.
- Приватный `SnapshotPackageCandidate { version: String, cf_name: String }` описывает версию и имя CF, полученные из проверенного собственного контракта релиза.
- Приватный `GitFlicPublisher::snapshot_package_candidate(&self, release: &RemoteRelease) -> Result<Option<SnapshotPackageCandidate>, IntegrationError>`: `None` для прежнего релиза без CF-контракта, в том числе после удаления его вложений при предыдущей попытке; неоднозначный/повреждённый CF-контракт — ошибка.
- Приватный `GitFlicPublisher::delete_snapshot_package_version(&self, candidate: &SnapshotPackageCandidate, cancellation: CancellationToken, deadline: Instant) -> Result<bool, IntegrationError>`: `true` только после успешного удаления и подтверждённого отсутствия; `false`, если версия уже отсутствовала.
- `ReleaseRetention::deleted_package_versions: usize` с `#[serde(default)]` — число подтверждённых удалений версий в текущем вызове.

- [x] **Step 1: Написать RED-тест успешной очистки своего старого CF-пакета.**

Добавить `gitflic_snapshot_retention_deletes_only_old_package_version`: текущий и два старых snapshot, retention=2. Старейший содержит собственный CF-контракт и корректную пару файлов. Проверить порядок `POST .../{packageUuid}/{version}/delete` → `GET` с 404 → `DELETE .../release/{releaseUuid}`; не должно быть удаления двух сохраняемых версий, обычного релизного пакета или всего пакета. `retention.deleted_package_versions == 1`.

- [x] **Step 2: Зафиксировать воспроизведение дефекта.**

Run: `cargo test --test release_and_integrations gitflic_snapshot_retention_deletes_only_old_package_version -- --exact`
Expected: тест не проходит на исходном коде (поле отсутствует либо нет ожидаемого удаления версии), не из-за недоступного toolchain/сервера.

- [x] **Step 3: Дополнить тесты защит и повторов перед реализацией.**

Использовать существующий scripted HTTP server, не настоящий GitFlic. Для каждого сценария проверять trace запросов, а не только статус результата:

| Тест | Проверяемый результат |
|---|---|
| `gitflic_snapshot_retention_rejects_shared_package_before_writes` | Обычный сохраняемый релиз на другой странице ссылается на ту же собственную версию; ошибка, ни одного POST/DELETE. Повторить для сохраняемого snapshot. |
| `gitflic_snapshot_retention_follows_package_pagination` | Свой Generic-пакет найден на второй странице; чужие owner/name/type и неоднозначные дубликаты не приводят к удалению. |
| `gitflic_snapshot_retention_rejects_foreign_or_malformed_contract` | Несоответствие tag/commit/version, чужой origin/project/package, неправильная пара файлов, лишний файл, повреждённый CF-контракт: ошибка до удаления. |
| `gitflic_snapshot_retention_resumes_after_package_was_deleted` | Своя версия или пакет уже отсутствует: продолжить удаление релиза и тега, счётчик версий 0. |
| `gitflic_snapshot_retention_keeps_release_on_registry_failure` | POST отвечает 403/500 либо транспортной ошибкой: ошибка, запись этого релиза не удаляется. |
| `gitflic_snapshot_retention_verifies_deleted_package_version` | POST успешен, но GET всё ещё возвращает версию либо 403/500: ошибка, релиз сохранён. Только подтверждённый 404 разрешает следующий шаг. |
| `gitflic_snapshot_retention_retry_after_release_delete_failure` | Версия удалена, DELETE релиза не удался; второй publish видит 404 версии и завершает очистку без повторного удаления пакета. |

Сохранить проверку legacy-вложений в существующем retention-тесте. Расширить `legacy_release_retention_without_deleted_git_tags_deserializes`: новое поле в старом JSON отсутствует и читается как 0. Существующие preview/tag-проверки должны доказывать отсутствие новых registry-запросов в этих режимах.

- [x] **Step 4: Реализовать минимальное изменение протокола.**

Сохранить полный результат пагинированного `list_releases`, прежним способом выбрать удаляемые snapshot-релизы и отдельно определить все сохраняемые релизы. До первой мутации подготовить кандидатов и сравнить их версии с каноническими ссылками сохраняемых релизов. Собственный origin/project/package/version сравнивать через `url::Url` и канонические правила существующего publisher-а, без запросов на адрес из описания. Имена CF и checksum должны соответствовать существующему контракту; не вводить новый формат.

Пакет искать пагинированным GET `/registry/project/{owner}/{project}/package?size=100&page=N`, ограничив число страниц по принятому в модуле пределу 100. Требовать единственный `type=generic`, `name=project` в своём проекте. Версию читать GET `/registry/project/{owner}/{project}/package/{packageUuid}/{packageVersion}`. Проверить совпадение версии и точный набор имён CF/CF.sha256 из контракта. UUID и версию экранировать существующим `encode`.

Удаление: POST того же пути версии с `/delete`; после успешного ответа — GET версии, ожидается 404. При 404 на POST всё равно подтвердить отсутствие GET. Пустой список пакетов или 404 при первоначальном GET версии означает `false`; ошибки авторизации, сервера, разбора и пагинации не трактовать как отсутствие. Затем выполнить прежнюю очистку вложений, записи релиза и тегов. Увеличивать счётчик только при `true`. Не вводить отдельную службу, обход orphan-пакетов или новые зависимости.

- [x] **Step 5: Проверить GREEN и весь интеграционный набор.**

Run: `cargo test --test release_and_integrations gitflic_snapshot_retention`
Expected: все новые и прежние snapshot-retention тесты проходят.

Run: `cargo test --test release_and_integrations`
Expected: весь набор проходит, включая preview, теговые релизы, старый JSON и GitLab. При новом падении исправить причину; не ослаблять сохранность пакетов ради GREEN.

- [x] **Step 6: Проверить оформление и Rust.**

Run: `cargo fmt --all -- --check`
Run: `cargo clippy --all-targets -- -D warnings`
Run: `git diff --check`
Expected: команды завершаются с кодом 0. Политики других CI checks изучить по текущим workflow перед исполнением; не добавлять новые требования toolchain.

- [x] **Step 7: Собрать стандартный комплект.**

Run из корня: `.\build-release.ps1`
Expected: `build/release/windows/v8-ci.exe`, `v8-ci_gui.exe`, `build/release/linux/gnu/v8-ci`, `build/release/linux/musl/v8-ci`, контрольные суммы и `v8_ci_v<версия Cargo.toml>.zip` присутствуют; хеши совпадают с соответствующими файлами. До запуска проверить блокировки существующих EXE и сохраняемые результаты сборки, не останавливая процессы пользователя.

- [x] **Step 8: Финальное ревью и локальный коммит.**

Проверить дифф на соответствие выбранному подходу: вне собственного GitFlic snapshot-пакета новых мутаций нет. Получить независимое ревью реализации перед завершением. После прохождения проверок создать локальный коммит `fix: remove CF packages with expired GitFlic snapshots`, включив связанные изменения и проверенные документы. Push и серверное развёртывание не выполнять.

## Self-review плана

Покрыты требования дизайна: ограничение N; package-only deletion в своём проекте; legacy-вложения; пагинация; защита общих версий по полному списку релизов; удаление версии до записи релиза; 404 и повтор после частичного сбоя; счётчик и старый JSON; preview/tag/GitLab; штатная сборка. Исторические orphan-пакеты намеренно вне области задачи.

## Передача в реализацию

План согласован пользователем и исполняется основным агентом в текущей сессии с независимым ревью Sol High. Это одно связное изменение одного механизма. Документы расположены в игнорируемом каталоге `docs/superpowers/`; для включения в ветку добавлять только эти конкретные файлы через `git add -f`, не менять общий `.gitignore`.

## Проверка реализации — 2026-11-19

- Воспроизведены RED-сценарии отсутствующего удаления пакета, ссылок в обычном тексте и с URL-экранированием, повтора legacy-очистки после удаления вложений и пустого HAL-ответа реестра.
- `cargo test --test release_and_integrations`: 67 passed, 0 failed. Проверены сохранение N=2, ссылки сохраняемого релиза на следующей странице, безопасные повторы и отсутствие новых операций GitLab/preview/tag.
- `cargo fmt --all -- --check` и `git diff --check`: успешно.
- Строгий Clippy блокируют три прежних `clippy::collapsible_if` в `src/runner/effective.rs` (930, 942, 948); файл идентичен HEAD и не изменялся. `cargo clippy --all-targets -- -D warnings -A clippy::collapsible_if` проходит.
- Независимое ревью `gpt-6.1-sol` / high: замечание о повторе legacy-очистки исправлено и проверено; проверка счётчика дополнена. После повторного ревью подтверждённых блокеров нет.
- Реализация в `fix/16_gitflic_snapshot_retention`; отдельный worktree `fix/17_infobase_corruption` не изменяется.

## Актуализация main и версии

По запросу пользователя локальный `main` (`fc44a68`) влит в фикс-ветку без конфликтов: merge `35d9b20`. После слияния полный `cargo test` завершился успешно: 782 passed, 0 failed, 4 ignored. Независимое повторное ревью Sol High относительно `main` подтвердило отсутствие проблем.

Версия повышена с 0.1.21 до 0.1.22 в Cargo.toml и Cargo.lock. GUI берёт версию из Cargo.toml; проверка Docker-runtime в GUI-тесте теперь использует InformationalVersion вместо постоянной строки 0.1.21. CHANGELOG.md описывает очистку snapshot-пакетов и диагностику повреждённой серверной ИБ, пришедшую из main без повышения версии. Эти изменения отдельно проверены Sol High; замечаний нет. После повышения версии `cargo test --bin v8-ci`: 2 passed; Clippy с прежним исключением `collapsible_if` проходит.

В установленном SDK .NET 10.0.404 ILLink.Tasks обновлён до 10.0.15, тогда как lock-файл фиксирует 10.0.14. Для стандартной сборки применяется process-local `CustomBeforeMicrosoftCommonTargets` с выбором зафиксированного KnownILLinkPack 10.0.14, как в проверенной сборке main. Исходники, зависимости и SDK не изменяются.

## Итог проверки

Стандартный `build-release.ps1` успешно сформировал релиз 0.1.22 в `build/release`: Windows CLI/GUI, Linux GNU/musl и `v8_ci_v0_1_22.zip`. Контрольные суммы четырёх бинарников совпали с sidecar-файлами и содержимым ZIP; целостность ZIP проверена. CLI `--version` и ProductVersion GUI равны 0.1.22. GUI-тест `ProjectIdentityTests.TitleUsesUnifiedCargoVersion`: 1 passed. Форматирование и `git diff --check` прошли.

Работа сохранена локально в `fix/16_gitflic_snapshot_retention`: реализация `70256f2`, актуализация main `35d9b20`, повышение версии и итоговые документы — следующим коммитом. Main является предком текущей ветки. Push, новая публикация GitFlic и серверная установка не выполнялись.
