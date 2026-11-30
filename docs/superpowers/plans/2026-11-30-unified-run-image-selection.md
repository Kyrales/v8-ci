# Unified run image selection Implementation Plan

> **For agentic workers:** Use superpowers:executing-plans to implement this plan task-by-task.

**Goal:** Один сохранённый выбор CI-образа в «Серверах» и «Запуске», локально и для SSH без CI-провайдера.
**Architecture:** Существующий WorkingImage локального проекта сохраняется без изменения формата. Для SSH добавить в ServerProfile отдельные DirectImages (ключ: canonical LocalProjectKey ProjectId + ConfigurationPath); WorkingImage остаётся исключительно значением провайдера. ServerRunImages разрешает эффективный образ и выполняет проверенное назначение. Общие существующие проверки ImageCompatibility и ProjectImages переиспользуются.
**Tech Stack:** C#, WPF, xUnit; без новых зависимостей.
**Spec:** Согласованные требования в текущем чате 2026-11-30.

## Constraints / review focus
- Нет GitLab: явное назначение для проекта+сервера, без LastBuiltImage/latest fallback.
- Подключение/отключение GitLab не удаляет DirectImages; подключённый провайдер не допускает fallback.
- Быстрый выбор только из образов проекта; назначенный образ виден даже при старом имени.
- Только короткая проверка при назначении; отказ оставляет прежний выбор. Проверка ID после probe.
- Смена проекта/подключения при await не должна сохранить выбор другому проекту; назначение и запуск недоступны при работающей проверке.

## Task 1: SSH selection and persistence
Files: Servers/ServerProfile.cs; new Servers/ServerRunImages.cs; Views/ServersView.Maintenance.cs, ServersView.xaml.cs; tests ServerImageSelectionTests.cs and new ServerRunImagesTests.cs.
- [x] Add failing tests: no-provider row offers «Использовать для CI» without digest; per-project isolated selections; provider priority; disable/re-enable preserves direct selection.
- [x] Add DirectImages property and resolver WithSelection/Get using canonical project key; implement bounded remote compatibility check, tag recheck, save only current project/connection.
- [x] Server card and image list use effective selection for highlighting/protection; GitLab activation unchanged. Retain saved choice when provider configuration changes.
- [x] Run targeted tests and commit only owned paths.

## Task 2: Run screen parity
Files: Views/DirectRunsView.xaml/.cs; RunView.xaml/.cs; new RunViewModel.ImageChoices.cs; Shell/ShellViewModel.Servers.cs; tests DirectRunScreenTests.cs and image selector tests.
- [x] Add failing tests for no implicit image fallback and matching top summary + management button and quick picker in both modes.
- [x] SSH top summary «Образ запуска CI: <profile> · <reference>» and «Управление образом» go to connected server Images. Quick picker lists project images and saves through same checked selection; provider mode has no override.
- [x] Local quick picker inside launch parameters loads asynchronously on opening (no Docker at each redraw), filters through ProjectImages, checks compatibility and uses LocalImageCatalog.SelectAsync; top summary invalidates.
- [x] Synchronize persisted selections on navigation and refresh. No unrelated reset of previous run results when selection changes. No successful selection on stale owner.
- [x] Run targeted policy/image/navigation tests. Independent Sol High implementation review; fix findings.

## Task 3: Release
- [x] Check GUI process; if running ask user to close without killing it.
- [x] Run .\build-release.ps1; verify Windows/Linux binaries, SHA256 and archive, packaging tests.
- [x] Record checks in review document. No push; preserve unrelated staged docs.

## Sol High review corrections
- DirectImages values store reference + immutable ID; string key is canonical ProjectId + ConfigurationPath serialized as JSON pair, avoiding delimiter collisions. Round-trip test required.
- ServerDirectRun accepts ExpectedImageId and supports digest references; reject retagged image before launch.
- Protect every saved DirectImages ID/ref from deletion, including another project and hidden selection under provider.
- Project filtering uses project identity and project selection only; excludes global LastBuiltImage as affiliation evidence.
- Local quick select reserves project through existing catalog and rejects cancelled/stale view before final persistence.



## Clarification: quick selection is one-run only

User clarified during delivery: quick picker must NOT persist the project working image.
- «Серверы → Образы → Использовать для CI» remains persistent.
- Both quick pickers check compatibility and keep a transient reference+ID for the next successful submission; validation/plan use it too.
- Successful launch consumes transient selection; failed preparation retains it for retry. Reopening the view/session uses persistent choice.
- GitLab remains provider controlled, without transient overrides.
- Add tests: CommandBuilder run/validate/plan override leaves preferences unchanged, next command uses saved choice; SSH check-only leaves settings unchanged.
