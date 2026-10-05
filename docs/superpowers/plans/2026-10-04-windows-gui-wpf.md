# WPF-приложение v8-ci_gui — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Создать автономный Windows EXE, охватывающий настройки CI с нуля, копирование проекта, запуск, Docker, результаты и историю.

**Architecture:** Одно WPF-приложение и один тестовый проект. ViewModel связывают формы с текстовыми документами и сервисами; отдельный Process управляет CLI. Истина о выполнении хранится в CLI run store, GUI хранит только свои настройки, привязки и наблюдение процессов в LocalAppData.

**Tech Stack:** C# / .NET 10 (`net10.0-windows`, `win-x64`), WPF, System.Text.Json, Process, Windows DPAPI, YamlDotNet; xUnit с собственным STA test helper. SDK `10.0.401` установлен на текущем хосте; версии NuGet при первом restore закрепить в lock-файлах.

**Spec:** [Спецификация](../specs/2026-10-04-windows-gui-design.md), [макеты](../mockups/2026-10-04-windows-gui-mockups.md), [CLI-план](2026-10-04-windows-gui-cli-contracts.md), [общий план](2026-10-04-windows-gui-implementation.md).

## Global Constraints

- `AssemblyName=v8-ci_gui`, `UseWPF=true`, `SelfContained=true`, `PublishSingleFile=true`, `IncludeNativeLibrariesForSelfExtract=true`, `PublishTrimmed=false`.
- `[package].version` Cargo.toml — единственный источник release version CLI/GUI; сейчас `0.1.14`. Заголовок окна и бренд `v8-ci <версия сборки>`; WPF Version/InformationalVersion синхронизируются автоматически.
- Один проект приложения `gui/V8Ci.Gui`, один тестов `gui/V8Ci.Gui.Tests`; не добавлять сервер, браузер, второй scheduler или универсальный framework плагинов.
- Контекст проекта — канонический путь локального репозитория; полный путь виден на каждой вкладке. Формы — черновик, запись только общим «Сохранить».
- Девять разделов: Запуск, Проект, Базы и профили, Конвейер, Тесты, Docker, Интеграции, Политика хоста, История. Мастера нет.
- Пароли скрыты; раскрытие выбранного поля сбрасывается при закрытии. Unset, пустое значение и secret — разные состояния.
- Политика по умолчанию `%LOCALAPPDATA%/v8-ci-gui/policies/<project-id>/host-policy.yaml`; секреты DPAPI CurrentUser вне репозитория.
- Любые active/unknown операции блокируют сохранение используемых канонических файлов, включая внешние shared файлы. Редактировать черновик можно.
- Стиль по `assets/v8_logo.jpg`, короткие русские подписи; подсказки конкретных полей по наведению/фокусу, ошибки видимы постоянно.
- Минимум 1024×720 DIP; ниже 1280 DIP боковые панели перестраиваются. Проверка 100/150/200% DPI, keyboard navigation и screen reader.
- Не копировать в новый проект исходники, .git, историю, run store, базы, контейнеры, секреты, handoff и доверие внешним скриптам.
- Docker build/pull доступны на Docker со своим журналом и на «Запуске» через один operation registry/transport. CI pipeline запускается только на «Запуске»; обновление образа не запускает CI автоматически.

## Review Focus

1. Junction, разный регистр и две ссылки на один репозиторий — одна идентичность и один active lock; G1/G9.
2. Частичная запись либо внешнее изменение YAML/env — черновик остаётся dirty, diff виден, запуск заблокирован; G2.
3. Секрет в неизвестной строке env/аргументе и непроверенный скрипт при импорте — никаких автоматических переносов/исполнения; G4/G6/G13.
4. PID reuse, partial JSON, staged invocation-finished — нет ложного завершения/управления; G8/G9.
5. Tag поменял ID после проверки либо сохранение CI_IMAGE не удалось после успешного build — образ и применение имеют разные статусы; G11/G12.

---

## Карта файлов и типов

- `gui/V8Ci.Gui.sln`, `gui/global.json`, `gui/Directory.Build.props` — воспроизводимая сборка; pin SDK 10.0.401 с согласованным rollForward.
- `gui/V8Ci.Gui/V8Ci.Gui.csproj`, `App.xaml`, `App.xaml.cs`, `Shell/MainWindow.xaml`, `MainWindow.xaml.cs`, `ShellViewModel.cs`, `Theme/Colors.xaml`, `Controls.xaml`, `Assets/v8_logo.jpg`, `Assets/v8-ci_gui.ico` — приложение, встроенные logo/icon и стили. Изображение копировать из существующего `assets/v8_logo.jpg`, icon получить из него.
- `Projects/` — repo identity, переключение и import; `Configuration/` — schema/поля, text patches, сохранение; `Security/` — env/secrets/policy.
- `Execution/` — снимок команды, CLI transport, readiness/операции; `Runs/` — run reader, журнал, история и результаты; `Docker/` — image selection, recipes, adapter.
- `Views/RunView.xaml`, `ProjectView.xaml`, `ProfilesView.xaml`, `PipelineView.xaml`, `TestsView.xaml`, `DockerView.xaml`, `IntegrationsView.xaml`, `PolicyView.xaml`, `HistoryView.xaml` и одноимённые ViewModel рядом с View — экраны без отдельного набора слоёв для каждой формы.
- `gui/V8Ci.Gui.Tests/` — ниже указаны конкретные тесты; `Fixtures/` — безопасные конфигурации, JSON/CLI snapshots; `Sta.cs` — выполнение WPF теста в STA.
- `gui/V8Ci.Gui/Assets/Schemas/`, `Assets/Docker/` — закреплённые schemas и recipes; `docs/gui-field-coverage.md` — матрица полей/форм/проверок.

Общие типы задаёт G1 в `Projects/ProjectIdentity.cs` и `Execution/OperationModels.cs`: `ProjectIdentity(string Id, string RepositoryPath)`, `OperationKind` (Validate, Plan, Run, Continue, Cleanup, Clean, DockerPull, DockerBuild), `OperationState` (Prepared, Starting, Running, Cancelling, Succeeded, Failed, Unknown), `OperationSnapshot(Guid Id, ProjectIdentity Project, OperationKind Kind, string Executable, IReadOnlyList<string> Arguments, string WorkingDirectory, IReadOnlyDictionary<string,string> Environment, IReadOnlyList<string> LockedPaths)`. Snapshot неизменяемый; секретные Environment не сериализовать. `OperationRecord` хранит snapshot без Environment, PID, process creation time, executable identity, optional run_id/run_root, Docker context/endpoint, state и время. Сигнатуры сервисов ниже — точки соединения задач; дополнительные private методы не являются общим API.

### G1. Рабочая оболочка и общий контекст проекта

**Files:** Create solution/build files, App/Shell/Theme из карты; `Projects/ProjectIdentity.cs`, `ProjectCatalog.cs`, `Execution/OperationModels.cs`; `gui/V8Ci.Gui.Tests/V8Ci.Gui.Tests.csproj`, `ProjectIdentityTests.cs`, `Sta.cs`.

**Interfaces:** Produces `ProjectCatalog.Open(string repositoryPath) -> ProjectIdentity`, `ShellViewModel.SelectProjectAsync(ProjectIdentity project, CancellationToken ct) -> Task<bool>` и типы выше. SelectProject связывает все вкладки с одним контекстом; G2 добавит проверку dirty перед переключением.

- [x] Написать `AliasesResolveToOneProject`: `Assert.Equal(normal.Id, junction.Id); Assert.Equal(normal.Id, caseVariant.Id); Assert.NotEqual(normal.Id, otherRepo.Id);`. Fixture создаёт настоящую Windows junction в temp и удаляет только свои пути; если права недоступны — явно отметить непроверенный сценарий, не заменить сравнение строкой. Добавить `TitleUsesUnifiedCargoVersion`: `Assert.Equal(cargoPackageVersion, assemblyInformationalVersion); Assert.Equal($"v8-ci {cargoPackageVersion}", shell.WindowTitle); Assert.Equal(shell.WindowTitle, shell.BrandTitle);`. Ожидаемую версию читать независимо из `[package]`, не фиксировать навсегда строкой `0.1.14`.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter AliasesResolveToOneProject`; ожидается FAIL до resolver.
- [x] Реализовать canonical identity через Windows final path, shell с полным repo path, быстрым выбором/добавлением проекта и девятью вкладками, пустой проект и две карточки + «Все N». В Directory.Build.props прочитать version только из секции `[package]` корневого Cargo.toml через MSBuild property functions до вычисления assembly version; задать Version/InformationalVersion и отключить добавление source revision к отображаемой версии. Shell.WindowTitle/BrandTitle получают assembly InformationalVersion. При отсутствующей/невалидной версии build должен завершаться ошибкой, не подставлять default. Извлечь цвета logo в ресурсы, состояния подписывать словами/иконкой. Добавить карточкам полный tooltip, ID и обозначение выбранного запуска. Зафиксировать зависимости и lock files.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln` и `dotnet build gui/V8Ci.Gui.sln`; ожидается PASS. Открыть настоящий shell и проверить переключение проекта на всех вкладках; визуальные результаты сохранить для G15.
- [x] `git add gui`; `git commit -m "feat(gui): add WPF shell and shared project context"`.

### G2. Документы, черновики и согласованное сохранение

**Files:** Create `Configuration/DocumentSet.cs`, `TextPatch.cs`, `SaveCoordinator.cs`; `gui/V8Ci.Gui.Tests/DocumentSaveTests.cs`; Modify `Shell/ShellViewModel.cs`.

**Interfaces:** Produces `DocumentSet.LoadAsync(ProjectIdentity project, CancellationToken ct) -> Task<DocumentSet>`, `ApplyPatch(string documentPath, TextPatch patch) -> void`; `SaveCoordinator.SaveAsync(DocumentSet documents, IReadOnlySet<string> lockedPaths, CancellationToken ct) -> Task<SaveResult>`. Define `TextPatch(int Start, int Length, string Replacement)`, `SaveResult(bool Success, IReadOnlyList<string> WrittenPaths, IReadOnlyList<string> Diagnostics)`. DocumentSet хранит исходный text/hash, draft, validation и unresolved-write flag.

- [x] Написать `UnknownFieldsAndCommentsSurvive`, `ExternalEditRequiresReloadOrDiff`, `PartialSaveKeepsDirtyAndBlocksRun`, `InvalidTextCannotBeOverwrittenByForm`: `Assert.Contains("# user comment", saved); Assert.Contains("custom_key:", saved); Assert.False(result.Success); Assert.True(documents.IsDirty); Assert.False(documents.CanExecute);`. Fault injection — failure второго replace после первого, не фиктивное нарушение всего Save.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter DocumentSaveTests`; ожидается FAIL.
- [x] Реализовать YAML parser + точечные текстовые изменения по spans, JSON node edits, preservation неизвестных полей/комментариев; когда точное сохранение невозможно — обязательный diff до замены. Перед записью всех файлов проверить hashes/locks/валидацию, затем temp/backup/atomic replace каждого. Partial failure требует восстановления/согласованного сохранения; общего filesystem transaction не обещать. Переключение dirty: сохранить/отбросить/отмена. Внешний config root отличать от repository root.
- [x] Повторить команду тестов; ожидается PASS. Проверить shared canonical file между двумя проектами: locked save запрещён, draft доступен.
- [x] Добавить файлы G2 и `git commit -m "feat(gui): preserve configuration drafts and safe saves"`.

### G3. Полный конструктор настроек и schemas

**Files:** Create `Configuration/FieldCatalog.cs`, `FieldValidation.cs`, `Assets/Schemas/v8project.schema.json`, `v8project.local.schema.json`, `vanessa.schema.json`; Views/VM Project, Profiles, Pipeline, Tests, Integrations; `gui/V8Ci.Gui.Tests/FieldCoverageTests.cs`, `docs/gui-field-coverage.md`.

**Interfaces:** Consumes G2 documents. Produces `FieldCatalog.All -> IReadOnlyList<FieldDescriptor>`; define `FieldDescriptor(string Document, string JsonPath, string Section, string Editor, string ValidationRule, bool SecretReference)`. `FieldValidation.Validate(DocumentSet documents) -> IReadOnlyList<string>`. Schemas runner закрепить по проверенному revision `F:/1C/Projects/v8-runner-rust`; VA — по используемой CLI версии/образцу, записать происхождение и hash, не объявлять произвольный JSON поддерживаемой схемой.

- [x] Написать `EverySupportedFieldHasEditorAndValidation`, `V1IsReadOnly`, `ParallelFieldsRequireCapability`, `RelativePathsUseDocumentOwner`: `Assert.Empty(unmappedPaths); Assert.False(v1.CanSave); Assert.False(unsupported.CanEnableParallel); Assert.Equal(expectedConfigOwnedPath, resolvedPath);`. Получить список полей из Rust serde model и runner schemas, а не из того же FieldCatalog, который тестируется.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter FieldCoverageTests`; ожидается FAIL на непокрытых полях.
- [x] Реализовать матрицу «поле → вкладка/редактор → validation → path base → secret» для config v2, runner project/local и Vanessa JSON. Формы: инструменты/исходники/расширения, local/Docker, file/server/seed, DBMS/RAS/RAC, профили, executor env/args/cwd, именованные pipeline и порядок этапов, timeout, retry только тестов, тестовые наборы, Allure/Telegram/Gitflic. Для повторяемых/free-key данных — editable collection, не raw-only. YAML/JSON вкладка синхронизируется с G2. Параллельность отображать capability-gated с объяснением текущей неподдержки; конфигурацию будущего CLI не изобретать.
- [x] Повторить тест; ожидается PASS и ноль непокрытых поддерживаемых полей. Проверить roundtrip существующей fixture `tests/fixtures/config/` и копии `otus_JenkinsExample_EDT` без изменений исходника.
- [x] Добавить файлы G3 и `git commit -m "feat(gui): cover orchestrator and runner configuration fields"`.

### G4. env и секреты

**Files:** Create `Security/EnvDocument.cs`, `SecretStore.cs`, `EnvironmentSnapshot.cs`, `Views/EnvironmentEditor.xaml`, `EnvironmentEditorViewModel.cs`; `gui/V8Ci.Gui.Tests/EnvironmentTests.cs`; Modify `Views/ProfilesView.xaml`/VM.

**Interfaces:** Produces `EnvDocument.Parse(string text) -> EnvDocument`; `SecretStore.SetAsync(string projectId, string name, string? value) -> Task`; `EnvironmentSnapshot.CreateAsync(string projectId, EnvDocument document, IReadOnlyDictionary<string,string> inherited) -> Task<IReadOnlyDictionary<string,string>>`. Env entries имеют отдельное состояние Unset/Empty/Value/SecretReference. DPAPI blobs и refs — outside repo; возвращаемый snapshot существует только в памяти процесса.

- [x] Написать `EnvIsDataNotShell`, `DuplicateKeyRejectedWithoutValue`, `UnsetEmptyAndSecretDiffer`, `SelectedSourceOverridesInherited`, `SecretNotExportedOrLogged`: `Assert.Equal("$(touch nope)", parsed["LITERAL"]); Assert.False(File.Exists(marker)); Assert.Equal("", snapshot["EMPTY"]); Assert.DoesNotContain(secret, diagnosticAndSerializedRecord);`. Покрыть quotes/comments, Unicode, `$`, backtick, `#`, `=` и duplicate keys.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter EnvironmentTests`; ожидается FAIL.
- [x] Реализовать parser без выполнения/expansion, неизвестные строки сохранить; форма env для всех логинов/паролей и произвольных переменных. DPAPI CurrentUser default, plaintext `.env` — явный выбор с сообщением до сохранения. Reveal только выбранного поля. Переменные накладывать на inherited только при явном значении выбранного источника; не менять глобальную среду. `${NAME}` не заменять значением в YAML; container env разрешает policy.
- [x] Повторить тест; ожидается PASS, DPAPI roundtrip на Windows. Проверить отсутствие секретов в fixture logs, args, records и error messages.
- [x] Добавить файлы G4 и `git commit -m "feat(gui): edit env and protect per-project secrets"`.

### G5. Автоматическая минимальная политика хоста

**Files:** Create `Security/PolicyBuilder.cs`, `PolicyTrust.cs`, Views/VM Policy; `gui/V8Ci.Gui.Tests/PolicyTests.cs`; Modify `Configuration/SaveCoordinator.cs`.

**Interfaces:** Produces `PolicyBuilder.Build(ProjectIdentity project, DocumentSet documents, bool staged) -> PolicyDraft`; define `PolicyDraft(string Path, string Text, IReadOnlyList<string> Permissions, IReadOnlyList<string> TrustChanges)`. `PolicyTrust.Accept(string projectId, string contentHash) -> void`; approval связано с конкретным hash и explicit selection внешней policy.

- [x] Написать `AutoPolicyIncludesOnlyUsedReferences`, `UnusedAutoPermissionRemoved`, `RepositoryPolicyDoesNotGainTrust`, `StagedOffByDefault`: `Assert.DoesNotContain("UNUSED_SECRET", policy.Text); Assert.DoesNotContain("F:/", policy.MountRoots); Assert.False(importedPolicy.IsTrusted); Assert.False(policy.StagedEnabled);`. Mount root проверять как структурированный список, не substring всего YAML.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter PolicyTests`; ожидается FAIL.
- [x] Реализовать derived env permissions/mounts/shared locks и отдельно manual exceptions; политику включить в общий Save. При импорте/сохранении показать изменения доверия без обязательного посещения вкладки. Не доверять policy из репо/V8_CI_POLICY автоматически. Внешняя policy — explicit choice, readonly autogen. Staged включение добавляет только проверенные tools/roots/lease/runner instance; hash change сбрасывает readiness/trust.
- [x] Повторить тест; ожидается PASS. Сгенерированную policy проверить реальным CLI validate после C4.
- [x] Добавить файлы G5 и `git commit -m "feat(gui): derive minimal host policy from project settings"`.

### G6. «Копировать из другого проекта»

**Files:** Create `Projects/ProjectImport.cs`, `Views/ImportSettingsView.xaml`, `ImportSettingsViewModel.cs`; `gui/V8Ci.Gui.Tests/ProjectImportTests.cs`; Modify Views/VM Project.

**Interfaces:** Produces `ProjectImport.PrepareAsync(string sourceRepository, ProjectIdentity target, DocumentSet current, CancellationToken ct) -> Task<ImportDraft>`; define `ImportDraft(DocumentSet Documents, IReadOnlyList<string> UnresolvedPaths, IReadOnlyList<string> ResourceCollisions, IReadOnlyList<string> ExcludedFiles)`. Consumes G2–G5. Prepare не сохраняет/не запускает процессы.

- [x] Написать `ImportRebasesInternalAbsoluteAndRelativePaths`, `ExternalPathsRequireMapping`, `SecretsAndTrustNotCopied`, `ResourceCollisionBlocksExecute`, `SourceIsReadOnly`: `Assert.Equal(beforeSourceHashes, afterSourceHashes); Assert.Contains(target.RepositoryPath, rebasedPath); Assert.Empty(imported.SecretValues); Assert.False(imported.Documents.CanExecute); Assert.Equal(0, processStarts);`. Fixture включает external config root и неизвестное поле с похожим на путь значением.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter ProjectImportTests`; ожидается FAIL.
- [x] Реализовать кнопку в пустом и настроенном проекте, выбор repo и diff до общего Save. Rebase по владельцу документа и canonical source root; внешние/неизвестные paths требуют mapping/разбора. Переносить конфигурации всех разделов, VA, Docker recipes, безопасные GUI preferences и явно несекретные env; secret refs переносятся без значений, неизвестные потенциально чувствительные документы требуют просмотра. Исключить ресурсы/историю и trust; policy пересчитать. Проверить CI_IMAGE/DB/integration names: коллизия блокирует операции до нового имени или явного shared выбора. Перед заменой target draft dirty choice; v1 только диагностика.
- [x] Повторить тест; ожидается PASS. Приёмочный пример — read-only источник `F:/1C/Projects/otus_JenkinsExample_EDT`, target только temp repo.
- [x] Добавить файлы G6 и `git commit -m "feat(gui): copy and rebase settings from another repository"`.

### G7. CLI transport, readiness и параметры запуска

**Files:** Create `Execution/CliClient.cs`, `CliRequest.cs`, `CommandBuilder.cs`, `ReadinessService.cs`, `CliCompatibility.cs`; `gui/V8Ci.Gui.Tests/CliClientTests.cs`; Create `gui/V8Ci.Gui.TestProcess/V8Ci.Gui.TestProcess.csproj`, `Program.cs`; Modify Views/VM Run/Project.

**Interfaces:** Produces `CommandBuilder.Create(ProjectIdentity project, DocumentSet documents, CliRequest request, IReadOnlyDictionary<string,string> environment) -> OperationSnapshot`; `CliClient.StartAsync(OperationSnapshot snapshot, CancellationToken ct) -> Task<CliInvocation>`; define `CliInvocation` с process identity, event channel, completion `Task<int>`, `SendCancelAsync() -> Task`. `ReadinessService.CheckAsync(OperationSnapshot snapshot, CancellationToken ct) -> Task<ReadinessResult>`; ReadinessResult содержит CanRun, diagnostics и hashes проверенных files/context/image. Fake console — test-only dependency, не release artifact.

`CliRequest.cs` определяет immutable record-варианты `ValidateRequest(RunSelection Selection, StagedOptions? Staged, DockerExpectation? Docker)`, `PlanRequest(string Pipeline, string? Profile)`, `RunRequest(RunSelection Selection, StagedOptions? Staged, DockerExpectation? Docker)`, `ContinueRequest(StagedOptions Staged, DockerExpectation? Docker)`, `CleanupRequest(Guid RunId, string? RootId, DockerExpectation? Docker)`, `CleanRequest(TimeSpan OlderThan, string? RootId, bool DryRun)`, все наследуют `CliRequest`. `RunSelection(string Profile, string Pipeline, bool KeepFailedInfobase)`; `StagedOptions(string Through, string? ContextFile, string? CiProvider, string? HandoffIn, string? HandoffOut)`; `DockerExpectation(string Context, string Endpoint, string? ImageId)`. Пути в request нормализовать до absolute до snapshot, mutually exclusive context/provider проверить. Kind определяется вариантом request; произвольные incompatible combinations не строить. Для нового run endpoint из readiness текущего host, для cleanup — из saved identity. Эти параметры UI/повтора не записываются в DocumentSet.

- [x] Написать `ArgumentListPreservesSpacesAndUnicode`, `EnvironmentIsPerProcess`, `OldCliCannotRun`, `StagedUsesReadonlyPreflight`, `SelectedProfileAndPipelineDoNotMutateDocuments`, `CleanupUsesRequestedRunAndRoot`: `Assert.Equal(expectedArgs, child.Args); Assert.Equal(beforeGlobalEnv, afterGlobalEnv); Assert.False(oldCli.CanRun); Assert.Contains("--staged", validateArgs); Assert.Equal(0, resourceCreationCalls); Assert.Contains("non-default-profile", runArgs); Assert.Contains("selected-pipeline", runArgs); Assert.Equal(beforeDocumentHash, afterDocumentHash); Assert.Equal(request.RunId.ToString(), cleanupRunIdArg); Assert.Equal(request.RootId, cleanupRootIdArg);`. Fixtures использовать C1/C6; fake emits события C2 и noisy stderr.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter CliClientTests`; ожидается FAIL.
- [x] Реализовать ProcessStartInfo.ArgumentList/WorkingDirectory/Environment, concurrent stdout/stderr read, immutable snapshot, compatible flag check без запуска mutating команды старым CLI. Выбор profile/pipeline в «Запуске», validate и plan, отдельные ordinary/staged параметры context/through/handoff/keep-failed. Всегда передавать фактический absolute config path и выбранную policy явно: inherited V8_CI_POLICY не подменяет выбор пользователя. Зависимости/версии/лицензии проверять и объяснять, не устанавливать. Readiness сбрасывается на любой hash/context/image change; не выбирать pipeline по догадке. Secret env snapshot фиксируется при старте.
- [x] Повторить тест; ожидается PASS. После C6 проверить реальный CLI validate/plan в temp fixture без 1С мутаций.
- [x] Добавить файлы G7 и `git commit -m "feat(gui): launch compatible CLI with immutable operation settings"`.

### G8. Этапы, журнал и наблюдение run store

**Files:** Create `Runs/RunReader.cs`, `StageGraph.cs`, `LogReader.cs`; `gui/V8Ci.Gui.Tests/RunObservationTests.cs`; Modify Views/VM Run.

**Interfaces:** Produces `RunReader.ReadAsync(string runRoot, CancellationToken ct) -> Task<RunObservation>`; define RunObservation с last-good run/plan/results, IsStale, stage attempts и nullable counters. `LogReader.ReadPageAsync(string path, long offset, int maxBytes, CancellationToken ct) -> Task<LogPage>`; LogPage Text/NextOffset. `StageGraph.Build(RunObservation observation, bool parallelCapability) -> IReadOnlyList<StageNode>`; StageNode ID/parent/state/attempt/timing.

- [x] Написать `PartialJsonKeepsLastGoodState`, `InvocationFinishDoesNotMarkRunComplete`, `ParallelFixtureShowsTwoRunningChildren`, `LogReadIsBounded`, `SecretSplitAcrossBuffersIsRedacted`: `Assert.True(partial.IsStale); Assert.Equal(previous.RunId, partial.RunId); Assert.NotEqual("completed", staged.State); Assert.Equal(2, graph.Count(n => n.State == "running")); Assert.Equal("waiting", dependent.State); Assert.True(bytesRead <= maxBytes); Assert.DoesNotContain(secret, persistedLog); Assert.DoesNotContain(secret, displayedLog);`. Fixture параллельности тестирует отображение, не добавляет scheduler capability.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter RunObservationTests`; ожидается FAIL.
- [x] Реализовать tolerant polling/watch с debounce и bounded reads для run.json/plan.json/результатов, last-good при replace/partial write. Этапы/attempts графически, test groups/lanes готовы к будущему contract и выключены без capability. Журнал виртуализировать, фильтр stage/attempt, поиск, копировать/open file; auto-scroll выключается при прокрутке вверх. Перед сохранением/выводом process log применять redaction по фиксированному набору секретов операции; тестировать секрет, разделённый границей read buffer. Статус сборки берётся из CLI state, exit invocation показывает отдельно.
- [x] Повторить тест; ожидается PASS. Проверить большой журнал, русские пути и файл, заменённый во время чтения.
- [x] Добавить файлы G8 и `git commit -m "feat(gui): show live stages and bounded execution logs"`.

### G9. Несколько проектов, отмена и восстановление после сбоя

**Files:** Create `Execution/OperationRegistry.cs`, `OperationRecovery.cs`; `gui/V8Ci.Gui.Tests/OperationLifecycleTests.cs`; Modify CliClient, Shell/Run VM.

**Interfaces:** Produces `OperationRegistry.Reserve(OperationSnapshot snapshot) -> OperationRecord`, `Release(Guid operationId) -> void`, `GetLockedPaths() -> IReadOnlySet<string>`; `OperationRecovery.ReconcileAsync(CancellationToken ct) -> Task<IReadOnlyList<OperationRecord>>`. Records атомарно записывать в `%LOCALAPPDATA%/v8-ci-gui/operations/` до launch и после получения process identity/run-started.

- [x] Написать `DifferentProjectsRunTogether`, `AliasesAndSharedFilesAreLocked`, `CancelTargetsSelectedInvocation`, `ReusedPidIsUnknown`, `UnknownOperationBlocksSaveAndRun`: `Assert.Equal(2, active.Count); Assert.Throws<ResourceBusyException>(() => reserveAlias()); Assert.True(other.IsRunning); Assert.Equal(OperationState.Unknown, recovered.State); Assert.False(canSave);`. ResourceBusyException определить в OperationRegistry.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter OperationLifecycleTests`; ожидается FAIL.
- [x] Реализовать project/file/tag-context reservations, две глобальные карточки + весь список, переключение на конкретный project/run без смешения drafts. Cancel через stdin C2 и ожидание cleanup; Docker cancel отмечает неопределённый buildkit итог, не обещает остановить daemon. Close: остаться или отменить и дождаться; не обещать background execution после закрытия. Recovery сравнивает PID+creation+exe identity; restored alive process только наблюдается, stdin не восстановлен. Unknown блокирует affected files/resources; «отвязать» снимает только GUI ownership, не убивает process/не чистит CLI state.
- [x] Повторить тест; ожидается PASS. Вручную аварийно закрыть GUI на test process и проверить recovery после restart.
- [x] Добавить файлы G9 и `git commit -m "feat(gui): coordinate project operations and crash recovery"`.

### G10. История, результаты и повторный запуск

**Files:** Create `Runs/HistoryIndex.cs`, `ResultLinks.cs`; Views/VM History; `gui/V8Ci.Gui.Tests/HistoryAndResultsTests.cs`; Modify Run VM.

**Interfaces:** Produces `HistoryIndex.LoadAsync(ProjectIdentity project, CancellationToken ct) -> Task<IReadOnlyList<HistoryEntry>>`, `ResultLinks.ResolveArtifact(string runRoot, string candidate) -> string?`, `ResolveAllure(string candidate) -> Uri?`; HistoryEntry содержит optional pipeline/profile/config mapping. Повтор использует G7 CommandBuilder, не исторический command/env.

- [x] Написать `UnknownPipelineIsNotGuessed`, `CliOnlyRunRequiresUniqueMapping`, `RepeatUsesCurrentConfiguration`, `ArtifactEscapeAndReparseRejected`, `OnlyHttpAllureAccepted`: `Assert.Null(entry.Pipeline); Assert.Equal(currentHash, repeat.ConfigHash); Assert.Null(links.ResolveArtifact(root, "../outside")); Assert.Null(links.ResolveAllure("file:///C:/secret"));`. Проверить настоящую reparse/junction escape и неоднозначные shared build roots.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter HistoryAndResultsTests`; ожидается FAIL.
- [x] Реализовать поиск/status/newest first/full ID copy и details. «Открыть результаты» переводит в «Запуск» конкретной сборки, возврат сохраняет filters; настройки следующей сборки не меняются. Повтор — новый UUID с current source/config/secrets, отсутствующий pipeline выбрать заново, dirty/active ограничения сохранить. CLI-only history связывать только однозначно, GUI metadata не писать в CLI store. Artifact canonical containment/existence/type, открыть папку либо файл безопасным viewer; auto execute запретить. Allure только фактический http(s) URL, unknown metrics не показывать нулём.
- [x] Повторить тест; ожидается PASS. Проверить завершённую сборку и повтор на temp repo с реальным CLI.
- [x] Добавить файлы G10 и `git commit -m "feat(gui): browse build history and reopen run results"`.

### G11. Готовый Docker image, context и обновление

**Files:** Create `Docker/DockerClient.cs`, `ImageSettings.cs`, `ImageApplication.cs`; Views/VM Docker; `gui/V8Ci.Gui.Tests/DockerImageTests.cs`; Modify CommandBuilder/ReadinessService.

**Interfaces:** Produces `DockerClient.ListImagesAsync(string context, CancellationToken ct) -> Task<IReadOnlyList<DockerImage>>`, `InspectAsync(string context, string reference, CancellationToken ct) -> Task<DockerImage>`; DockerImage Reference/Id/SizeBytes/Context/Endpoint. `ImageApplication.PrepareApply(DocumentSet documents, string variableName, DockerImage image) -> void` создаёт draft patch; G2 сохраняет. Pull — OperationKind.DockerPull через общий registry/Run.

- [x] Написать `FullRegistryReferencePreserved`, `ContextEndpointInvalidatesReadiness`, `PullFailureDoesNotApply`, `ImageSuccessAndEnvFailureAreSeparate`: `Assert.Equal("registry.gitflic.ru/project/rt-vt/onec-images/otus-jenkinsexample-edt-ci:8.5.1.1522_2026.1.2_dt", selected.Reference); Assert.False(changed.CanRun); Assert.Equal(oldValue, afterFailedPull); Assert.True(imageExists); Assert.False(envApplied);`.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter DockerImageTests`; ожидается FAIL.
- [x] Реализовать выбор context и local images с search/reference/tag/ID/size, manual remote reference; refresh списка отличается от pull. Все argv явно `docker --context NAME ...`, глобальный context не менять. Применение выбранного — draft/Save в выбранный env key и profile `${CI_IMAGE}`; существующее другое имя переменной сохранить, literal conversion через diff. «Обновить» запускает pull через общий registry/transport с журналом на Docker; на «Запуске» доступна та же операция, отдельного второго потока исполнения нет. Auto-apply только выбранной заранее опцией после exit0+inspect ID, locks по context/tag/project; C3 expected-ID и expected-endpoint из readiness передавать в CLI. Ошибка/отмена/env failure не стирают старую настройку. Same context/tag/image с изменённым endpoint после проверки должен быть отвергнут CLI до probe.
- [x] Повторить тест; ожидается PASS. С безопасным daemon выполнить list/inspect/pull отдельно от CI run и записать фактический endpoint.
- [x] Добавить файлы G11 и `git commit -m "feat(gui): configure and update Docker images by context"`.

### G12. Собственный image и файлы сборки

**Files:** Create `Docker/RecipeBuilder.cs`, `BuildContext.cs`, `Assets/Docker/Dockerfile.template`, `dockerignore.template`; `gui/V8Ci.Gui.Tests/DockerRecipeTests.cs`; Modify Docker VM.

**Interfaces:** Produces `RecipeBuilder.Generate(ProjectIdentity project, DockerBuildSettings settings) -> IReadOnlyDictionary<string,string>`; define DockerBuildSettings для registry/repository/tag, base image, supported OS recipe, 1C/EDT/runner versions, distribution paths, file/server/seed mode, context, cache/base-pull/apply options. `BuildContext.PrepareAsync(ProjectIdentity project, DockerBuildSettings settings, CancellationToken ct) -> Task<string>` создаёт allowlisted temp dir. Build request использует G1 snapshot и DockerBuild kind.

- [x] Написать `GeneratedFilesStayInRecipeDirectory`, `BuildContextExcludesSecretsAndLicenses`, `FailedBuildKeepsPreviousImage`, `UnsupportedDistributionIsDiagnosed`: `Assert.All(paths, p => Assert.StartsWith(".v8-ci/docker/", p)); Assert.DoesNotContain(".env", contextFiles); Assert.DoesNotContain(licenseFile, contextFiles); Assert.Equal(previousReference, configuredImage); Assert.False(unsupported.CanBuild);`.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter DockerRecipeTests`; ожидается FAIL.
- [x] Реализовать generated Linux Dockerfile и existing Dockerfile/script modes, `.v8-ci/docker/{Dockerfile,.dockerignore,scripts,build.env}` и несекретный `.v8-ci/gui/docker.json`. Build env отличается от project env; исходные external distribution paths остаются настройками, в temp context попадают только разрешённые необходимые файлы. Дистрибутивы 1С не считать license-файлами; license/secret не запекать и не передавать build args. Указать проверенную матрицу OS/base/package versions; неподдержанное сочетание — диагностика. Build через --iidfile, context/cache/pull-base отдельно, push/prune default false, отдельные явные операции. Build/pull доступны на Docker и «Запуске» через общий service, журнал доступен на обоих экранах, применение после verified ID — G11; CI запуск отдельный.
- [x] Повторить тест; ожидается PASS. Проверить хотя бы одну реальную поддерживаемую recipe на стенде с законно доступными distributions; без них не объявлять image пригодным для CI.
- [x] Добавить файлы G12 и `git commit -m "feat(gui): generate project Docker build recipes"`.

### G13. Универсальный adapter для проекта onec-images

**Files:** Create `Docker/ScriptAdapter.cs`, `Assets/Docker/onec-images-adapter.ps1`, `gui/V8Ci.Gui.Tests/DockerAdapterTests.cs`; Modify RecipeBuilder/Docker VM.

**Interfaces:** Produces `ScriptAdapter.PrepareAsync(ProjectIdentity project, string scriptPath, DockerBuildSettings settings, CancellationToken ct) -> Task<OperationSnapshot>`. Consumes G4 env parser, G9 locks и G11 verified image application. Adapter имеет allowlisted typed inputs, назначенные GUI output reference/iid paths; arbitrary script — отдельный explicit trust режим без обещания sandbox.

- [x] Написать `ShellMetacharactersNeverExecute`, `ContextPropagatesToEveryNestedDockerCall`, `PushAndPruneForcedOffInOperationEnv`, `EarlyTagOutputIsNotSuccess`, `ImportedScriptRequiresTrust`: `Assert.False(File.Exists(marker)); Assert.All(calls, c => Assert.Equal(context, c.Context)); Assert.Contains("PUSH_IMAGE=false", operationEnv); Assert.Contains("DOCKER_SYSTEM_PRUNE=false", operationEnv); Assert.False(earlyTag.CanApply); Assert.False(imported.CanExecute);`. Покрыть quotes/newlines/Unicode/control chars в путях и неподдержанную грамматику версий/registry.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter DockerAdapterTests`; ожидается FAIL.
- [x] Прочитать `F:/1C/Projects/RT_VT/onec-images/build-otus_JenkinsExample_EDT-ci.ps1`, связанный build-ci.ps1 и shell recipe; закрепить поддерживаемый revision/hash в adapter metadata. Реализовать универсальные typed project inputs вместо project-specific wrapper. Не передавать исходный .env в source/eval. Для legacy source/eval — unique protected operation env с Bash literal encoding, строгие numeric-dot versions, Docker registry grammar и допустимая suffix/revision grammar; unsupported path/option диагностировать. Для полноценной GUI recipe использовать собственный адаптированный wrapper без eval с явными argv/context/--iidfile; external repo не менять. Legacy script без propagated context/immutable ID может выполняться только после explicit trust и не даёт auto-apply; предложить controlled recipe mode. Требуются pwsh7/Git Bash, они проверяются. Reference output до build не означает успех: exit0 + iid + inspect mandatory. Temp files удалить, outputs редактировать только в GUI-owned paths, credentials не журналировать.
- [x] Повторить тест; ожидается PASS. На реальном onec-images recipe проверить что отсутствуют push/prune и все Docker calls используют выбранный context; результат применим только при ID contract.
- [x] Добавить файлы G13 и `git commit -m "feat(gui): adapt Docker scripts with explicit safe build inputs"`.

### G14. Очистка истории и managed ресурсов

**Files:** Create `Runs/CleanPreview.cs`, `Views/CleanPreviewView.xaml`, `CleanPreviewViewModel.cs`; `gui/V8Ci.Gui.Tests/CleanPreviewTests.cs`; Modify History VM/CommandBuilder.

**Interfaces:** Produces `CleanPreview.Parse(string json) -> CleanPreview`; model Complete/Roots/Actions/Counters, CanDelete=false при incomplete/errors. Consumes C5 clean JSON и G7/G9 operation transport. Managed cleanup выбирает конкретный run_id/root_id и использует сохранённую Docker identity C3.

- [x] Написать `IncompletePreviewCannotDelete`, `ActiveAndRetainedSkipsAreNormal`, `ChangedSweepShowsActualOutcome`, `ManagedCleanupDoesNotPretendDryRun`: `Assert.False(incomplete.CanDelete); Assert.True(completeWithSkips.CanDelete); Assert.Equal(actualDeleted, displayedDeleted); Assert.DoesNotContain("--dry-run", cleanupArgs);`.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter CleanPreviewTests`; ожидается FAIL.
- [x] Реализовать dry-run preview со scope/root/path/size/counters и отдельную фактическую clean команду с recheck CLI. Ошибки обхода запрещают delete; pre-store errors видны в журнале. Managed cleanup показывает сохранённые ресурсы как информацию, не гарантированный preview, и повторно проверяет ownership/context на CLI стороне. GUI самостоятельно базы/контейнеры не удаляет.
- [x] Повторить тест; ожидается PASS, сравнить fixture и реальный temp run store C5.
- [x] Добавить файлы G14 и `git commit -m "feat(gui): preview history cleanup and managed resource removal"`.

### G15. Автономная поставка, UX и сквозная приёмка

**Files:** Create `tools/publish-gui.ps1`, `.github/workflows/windows-gui.yml`, `gui/V8Ci.Gui.Tests/PackagingTests.cs`, `docs/windows-gui.md`, `docs/superpowers/reviews/2026-10-04-windows-gui-acceptance.md`; Modify `.github/workflows/portable.yml`, GUI project/Theme/Views по найденным дефектам.

**Interfaces:** Consumes C6 и G1–G14. Produces `tools/publish-gui.ps1 -OutputDirectory <path>` — win-x64 selfcontained EXE, CLI companion, manifest/checksums; существующие Linux CLI artifacts сохраняются. GUI test process не входит в output. Tag/push/release не выполняются без отдельного запроса пользователя.

- [x] Написать `PublishContainsSeparateGuiAndCli`, `ReleaseExcludesSecretsAndTestTools`, `PublishedCliAndGuiShareCargoVersion` с xUnit trait `Category=Packaging`: `Assert.True(File.Exists(Path.Combine(output, "v8-ci_gui.exe"))); Assert.True(File.Exists(Path.Combine(output, "v8-ci.exe"))); Assert.False(File.Exists(Path.Combine(output, "V8Ci.Gui.TestProcess.exe"))); Assert.DoesNotContain(".env", publishedFiles); Assert.Equal(cargoVersion, cliVersion); Assert.Equal(cargoVersion, guiVersion);`. Версию CLI получить через опубликованный exe --version, GUI — из assembly metadata/manifest опубликованного EXE. Проверять temp publish output реальной сборки, не список из того же скрипта. `output` брать из test env `V8CI_GUI_PUBLISH_DIR`; без него packaging test завершается явной ошибкой, обычные тесты исключают эту категорию.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.sln --filter 'Category=Packaging'`; ожидается FAIL до publish script/output. Не включать Packaging в обычный test gate до создания output.
- [x] Реализовать Windows CI restore --locked-mode/build/test/publish и добавление GUI archive/checksums в portable release flow; не требовать .NET на целевой машине. Добавить startup error для missing/incompatible CLI. Проверить UI целиком: 9 tabs, selected repo, 2+active cards, env forms, import, Docker modes, history/results/repeat, graph/log. Убрать длинные общие подсказки, оставить field hover/focus, стабильные tab order/automation names/status text; сравнить с утверждёнными макетами.
- [ ] Выполнить отдельно `dotnet restore gui/V8Ci.Gui.sln --locked-mode`, `dotnet build gui/V8Ci.Gui.sln -c Release --no-restore`, `dotnet test gui/V8Ci.Gui.sln -c Release --no-build --filter 'Category!=Packaging'` и `pwsh -File tools/publish-gui.ps1 -OutputDirectory artifacts/gui-win-x64`. Затем установить `$env:V8CI_GUI_PUBLISH_DIR = (Resolve-Path 'artifacts/gui-win-x64').Path` и выполнить `dotnet test gui/V8Ci.Gui.sln -c Release --no-build --filter 'Category=Packaging'`; убрать test env после проверки. Ожидается exit0. Проверить EXE на чистом Windows без установленного .NET. Пройти все сквозные сценарии общего плана, включая лицензированный CI стенд, 100/150/200% DPI, 1024×720 DIP, adaptive <1280 DIP, keyboard/screen reader. Сохранить SHA/versions/screenshots/commands/outcomes/непроверенные сценарии в acceptance; провести итоговое ревью ветки выбранным способом исполнения.
- [x] Файлы G15 и исправления итоговых ревью сохранены локальным коммитом `80df508` (`feat(gui): package Windows application and finalize project bindings`). Acceptance и отчёты добавлены адресно через `git add -f`. Полная проверка чистой Windows/DPI/accessibility остаётся отдельным незавершённым пунктом выше; push не выполнялся.

## Дополнительные правила исполнения

Каждую команду в шагах выполнять отдельно, не объединять shell separators. `git add` — только файлы задачи; перед commit просмотреть diff. Не изменять рабочие конфигурации `otus_JenkinsExample_EDT` и внешние scripts ради тестов: использовать temp copy. Unit/service tests проверяют опасные переходы и контракты; простые подписи и цвета проверяются на настоящем WPF окне, без тестов, повторяющих XAML. Вся функциональность G1–G15 входит в первую поставку; будущий параллельный scheduler остаётся границей CLI, а не оправданием убрать импорт, Docker или историю из поставки.
