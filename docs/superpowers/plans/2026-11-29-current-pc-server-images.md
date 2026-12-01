# «Текущий ПК» в «Серверах»: план реализации

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking. Для этой задачи предпочтительно выполнение основным агентом с независимым ревью на этапах: меньше накладных расходов и нет параллельного изменения связанных файлов.

**Goal:** Перенести работающую локальную сборку и управление образами в простой мастер «Серверы → Текущий ПК», сохранив существующие локальные запуск/историю и SSH-сценарий.

**Architecture:** Общая форма состава и существующие Docker/SSH-операции; локальный путь выполняет Docker CLI на Windows, не имитирует SSH. Локальные предпочтения хранятся в пользовательской `.v8-ci`, а существующий запуск получает из них проверенную привязку образа. Новый механизм локального запуска и универсальную систему исполнителей не создаём.

**Tech Stack:** C# / .NET 10 WPF, существующие Rust CLI и Linux CI-рецепты, Docker Desktop Linux amd64, xUnit/STA, PowerShell `build-release.ps1`.

**Spec:** `docs/superpowers/specs/2026-11-29-current-pc-server-images-design.md` (включая уточнения о пользовательском хранилище и независимости от Legacy).

## Global Constraints

- «Текущий ПК» — встроенная первая цель, первоначальный выбор и выбор после смены проекта; SSH-профиль для него не создаём.
- Нет SSH/CI-блоков, зелёной точки подключения, серверных путей, обновления CLI/Docker и новых шагов «Использовать».
- Пользовательское хранилище: `%USERPROFILE%\.v8-ci\local-images.json`; существующий `servers.json` не меняем.
- `<проект>\.v8-ci\gui\docker.json` — только Legacy; после однократного импорта безопасных полей новый режим от него не зависит.
- Docker Desktop — локальный Linux Engine; произвольные/удалённые contexts и Windows Engine отклоняются. Идентичность проверяется по endpoint/fingerprint и Engine ID, а не имени context.
- Рецепт, Linux-дистрибутивы, скачивание v8-runner на ПК, комбинированный тег и варианты базы/EDT повторяют SSH-мастер. Linux CLI в образе — существующий `CiImageRuntime`.
- Локальная сборка не запускает `postPush`, SSH, публикацию образа, CI API и обновление удалённых серверов.
- Рабочий тег и ожидаемый ID изменяются согласованно; при сбое сохраняем/восстанавливаем прежнюю привязку. Не восстанавливаем поверх чужих изменений.
- Ни один шаг не меняет `sppr_gitflic` или живые CI-проекты для испытаний. Пользовательский GUI автоматически не останавливаем.
- Стандартный финальный релиз: `build-release.ps1`, без `-OutputDirectory`; проверяем четыре бинарника, суммы и архив.

## Review Focus

1. Удалённый `DOCKER_HOST`/переопределённый context с именем `desktop-linux`: не выполнить локальную операцию на другом сервере — задачи 2, 5.
2. Закрытие/повторный запуск GUI между заменой тега и сохранением ID: не принять неизвестный образ за рабочий — задача 3.
3. Смена профиля/проекта и пользовательские черновики во время сборки: не применить результат к другому месту и не сохранить посторонние правки — задачи 3, 4.
4. Удаление Legacy `docker.json` после импорта: локальные validate/run/clean и ожидаемый ID продолжают работать — задачи 1, 3, 7.
5. Одинаковые теги/ID на двух Engine и чтение секретов из credential helper: не удалить чужой образ и не вывести пароль в лог — задача 5.

## Границы файлов и контракты

Все новые пути ниже — под `gui/V8Ci.Gui/`; тесты — под `gui/V8Ci.Gui.Tests/`. Имена новых классов фиксируют границы ответственности, а не требуют общей платформы адаптеров.

- `Servers/LocalImageSettingsStore.cs`: записи локальной цели, атомарное чтение/сохранение, однократный импорт.
- `Docker/LocalDesktop.cs`: проверка локального Desktop и его Engine identity через существующий процессный/Docker-клиент.
- `Docker/LocalImageBuild.cs`: контекст/рецепт, запуск существующей сборочной операции, проверка кандидата и прогресс.
- `Docker/LocalImageApplication.cs`: фиксация выбранного профиля, согласованное применение тега/ID/проектной ссылки и восстановление.
- `Views/ImageCompositionView.cs`: общие поля состава из `ServersView.ImageBuild.cs`, без знания SSH/процессов.
- `Views/ServersView.Local.cs`: локальная карточка, переходы мастера и отображение результата.
- `Docker/LocalImageCatalog.cs`: локальные list/pull/remove/login и метаданные образов.
- `Docker/LocalRegistryCatalog.cs`: только доступ к каталогу/tags Registry V2 с локальной авторизацией; не публикация.
- Изменяем `ServersView.xaml(.cs)`, `ServersView.ImageBuild.cs`, `RegistryPullView.cs`, `RemoteImageBuildProgressView.cs` для общих элементов и локальной ветки.
- Изменяем `Shell/ShellViewModel.Servers.cs`, `.Docker.cs`, `.cs`, `Execution/CommandBuilder.cs`, `Views/RunViewModel.cs`, `Configuration/SaveCoordinator.cs`: источник локальной привязки, целевое сохранение и отложенная инициализация Legacy.
- `Docker/ImageSettings.cs`/`ImageApplication.cs` и существующие SSH-классы не становятся локальным хранилищем и не запускают Legacy-действия по косвенной ссылке.

Общие новые значения (размещаются рядом с использующим их классом):

```csharp
record LocalProjectKey(string ProjectId, string ConfigurationPath);
record LocalImageBinding(string? Profile, DockerImage Image, string EngineId);
record LocalApplyCheckpoint(Guid OperationId, LocalProjectKey Project,
    string? Profile, LocalDesktopInfo Desktop, string FinalReference, string Phase,
    DockerImage Candidate, string? OldFinalImageId,
    LocalImageBinding? PreviousBinding, LocalImageBinding DesiredBinding,
    IReadOnlyDictionary<string, string?> OriginalFileHashes,
    IReadOnlyList<string> ResourceKeys,
    string? ConfigurationRecoveryPath);
record LocalImagePreferences(RemoteImageInputs Composition,
    IReadOnlyList<LocalImageBinding> Bindings, LocalApplyCheckpoint? PendingApply);
record LocalDesktopInfo(DockerContextIdentity Identity, string EngineId, string Version);
record LocalBuildTarget(LocalProjectKey Project, string? Profile,
    LocalDesktopInfo Desktop, OperationSnapshot Owner, string FinalReference,
    string? OldFinalImageId);
record LocalBuildProgress(string Stage, string Message, long? Bytes, long? TotalBytes);
record LocalImageBuildResult(DockerImage? Candidate, string FinalReference,
    bool Verified, bool Uncertain, string? Error, TimeSpan Duration)
{
    public LocalApplyResult? Application { get; init; }
}
record LocalApplyResult(bool Applied, bool Uncertain, string Message);
```

`RemoteImageInputs` переиспользуется только как уже существующая модель состава. Локальное нормализующее преобразование всегда убирает `ExistingServerPath`, server scope, SSH/offline-настройки и серверный runner path; локальные действия не создают `IServerSsh`. При появлении необходимости расширять эту модель только ради локального пути — вынести общий состав без изменения SSH-поведения, а не добавлять фальшивые серверные значения.

Checkpoint сериализует только устойчивые данные target: project/config/profile, context/endpoint/fingerprint/Engine ID, ID операции, исходные хеши и имена зарезервированных ресурсов. `OperationSnapshot` целиком не сериализуется: environment/секреты не переносятся в JSON. Пароль базы хранится в `SecretStore` под ключом, вычисляемым из project/config и назначения `local-image-base`; отдельный пароль или изменяемая ссылка на секрет в JSON не нужны. Before/after байты проектной конфигурации остаются в существующем зашифрованном `RecoveryJournal`.

## Task 1: Пользовательское хранилище и первоначальные значения

**Files:** Create `Servers/LocalImageSettingsStore.cs`; test `LocalImageSettingsStoreTests.cs`.

**Interfaces:** `LocalImageSettingsStore(string? directory = null)`, `LocalImagePreferences? Read(LocalProjectKey key)`, `Task SaveAsync(LocalProjectKey key, LocalImagePreferences value, CancellationToken ct)`, `Task<LocalImagePreferences> InitializeAsync(LocalProjectKey key, DocumentSet documents, CancellationToken ct)`, `LocalImageBinding? FindBinding(LocalProjectKey key, string? profile, string reference)`.

- [x] Написать тесты `PersistsPerProjectConfigurationAndProfile`, `AtomicFailureKeepsPreviousFile`, `InitialImportCopiesOnlyWhitelistedFields`, `ExistingLocalPreferencesWinOverChangedLegacy`, `MissingLegacyIsValid`, `SecretsAreNotSerialized`. Проверки: путь заканчивается `.v8-ci/local-images.json`; `servers.json` не изменён; разные project/config/profile не смешаны; повторный импорт не выполняется; отсутствуют `postPush`, script/context/remote fields и пароль.
- [x] Запустить `dotnet test gui/V8Ci.Gui.Tests -c Release --no-restore --filter FullyQualifiedName~LocalImageSettingsStoreTests`; до реализации ожидается FAIL.
- [x] Реализовать JSON версии 1 с массивом записей project/config и привязками профилей; canonical project/config берём из `DocumentSet`. Атомарная замена и контроль исходной версии файла по образцу `ServerProfileStore`, без потери соседних записей. Для отсутствующего файла — пустое состояние; повреждённый не перезаписывать молча. Пароли — `SecretStore` с описанным выше вычисляемым ключом; в JSON их нет.
- [x] Для импорта читать Legacy-файл как данные, не создавать `DockerViewModel`. Белый список: исходные пути базы/платформы/EDT, версии и параметры источника runner. Импорт считается выполненным только после успешной атомарной записи записи проекта, даже если подходящих Legacy-полей нет. Рецепт `.dt`/1CD и «Без EDT» преобразуются явно; неоднозначное значение оставляется незаполненным с диагностикой.
- [x] Повторить тесты до PASS; `git diff --check`; коммит `feat: persist current PC image settings in user profile` только с файлами задачи.

## Task 2: Сборка кандидата в локальном Desktop

**Files:** Create `Docker/LocalDesktop.cs`, `Docker/LocalImageBuild.cs`; use `DockerClient.cs`, `DockerOperation.cs`, `BuildContext.cs`, `CiImageRuntime.cs`, `Servers/RunnerReleaseDownload.cs`, `RecipeBuilder.cs`; tests `LocalDesktopTests.cs`, `LocalImageBuildTests.cs`.

**Interfaces:** `LocalDesktop(string executable, OperationRegistry registry, IReadOnlyDictionary<string,string>? probeEnvironment = null)`; `Task<LocalDesktopInfo> ProbeAsync(OperationSnapshot owner, CancellationToken ct)`; `LocalImageBuild(string executable, OperationRegistry registry)`; `Task<LocalImageBuildResult> BuildAndApplyAsync(LocalBuildTarget target, RemoteImageInputs inputs, string? basePassword, IProgress<LocalBuildProgress> progress, Func<LocalImageBuildResult,CancellationToken,Task<LocalApplyResult>> apply, CancellationToken ct)`. Callback `apply` вызывается внутри finalize зарезервированной операции после проверки кандидата; его результат возвращается в `LocalImageBuildResult.Application`. Отдельный последующий вызов применения после освобождения build-операции не допускается.

- [x] Написать тесты: `RejectsRemoteEndpointEvenWithDesktopName`, `RejectsWindowsEngine`, `PinsLocalEndpointIgnoringRemoteEnvironmentOverrides`, `LocalContextContainsLinuxCliAndDownloadedRunner`, `DtAndFileBaseUseSameCombinedTagAsSsh`, `OptionalEdtIsExplicit`, `NoSshPushOrLegacyHook`, `CancellationDoesNotApplyCandidate`. Проверить отсутствие сетевых загрузок runner внутри Dockerfile и Windows EXE в Linux-образе.
- [x] Запустить фильтр `FullyQualifiedName~LocalDesktopTests|FullyQualifiedName~LocalImageBuildTests`; ожидается FAIL.
- [x] Probe использует `DockerRuntime.LocateExecutable`, `DockerClient.ListContextsAsync/InspectContextAsync` и native `docker info`: выбирает подтверждённый локальный named-pipe Desktop endpoint, `OSType=linux`, `Architecture=amd64/x86_64`, фиксирует `.ID`. `DOCKER_HOST/DOCKER_CONTEXT` не могут переопределить явно выбранный context; поддерживаемый local endpoint не определяется только строкой имени.
- [x] `BuildContext.PrepareAsync(ProjectIdentity, DockerBuildSettings, ct)` переиспользовать для копирования/распаковки исходников. В непользовательском контексте записать рецепт `ServerImageBuild.GenerateRecipe`/`RecipeBuilder.GenerateRemote`, подставив проверенную версию скачанного runner вместо placeholder; добавить Linux CLI через `CiImageRuntime.StageAsync`. Путь скачанного runner получен существующим `RunnerReleaseDownload`, а не компиляцией на сервере/в контейнере.
- [x] Одна внешняя резервация `OperationRegistry` под ID `target.Owner.Id` охватывает подготовку → сборку → проверку → применение/восстановление. Зарезервировать candidate, final tag, прежний ID и целевые файлы; записать существующий `ComponentBuildCheckpoint`. `DockerOperation.BuildReservedAsync` собирает **внутренний уникальный candidate tag**, не рабочий final tag. Его finalize-callback проверяет кандидата и вызывает применение задачи 3 **до освобождения общей резервации**. Обычный `BuildAsync`, снимающий блокировку между этими стадиями, здесь не используется. Перед/после mutation сверяем context/Engine. После сборки тем же локальным Docker-путём проверить версии CLI/runner, платформу, EDT/его отсутствие и наличие базы. Проверка незащищённой 1CD — `ibcmd` на копии базы; пароль не попадает в argv/build args/лог. Для защищённой базы сохранить явно описанное ограничение/диагностику, не обходить её лицензирование молча.
- [x] Отмена/неопределённость не меняет final tag/профиль. Рабочие файлы освобождаем только после подтверждённого окончания операции; удаляем только принадлежащий ей контекст. Проверки реальных Docker-процессов используют аргументы процессов, не shell-команды из введённых путей.
- [x] Finalize возвращает подтверждённый final image при успешном применении либо candidate при частичном результате без применения. Внешний владелец снимает резервацию только **после возврата `BuildReservedAsync` и его финальной проверки image ID**, а не внутри callback. Unknown сохраняет checkpoint и leases; подтверждённый rollback освобождает их только после проверки прежнего тега/файлов/store. Запись committed также проверяется на старте: успешной считается только согласованность всех трёх фактических состояний.
- [x] Получить PASS, отдельно прогнать существующие `RemoteImageBuildTests` и `DockerComponentTests` (workstation-тесты — отдельно с их штатным окружением). Коммит `feat: build current PC image candidates with existing Docker operations`.

## Task 3: Привязка к существующему локальному запуску без Legacy

**Files:** Create `Docker/LocalImageApplication.cs`; modify `Configuration/SaveCoordinator.cs`, `Execution/CommandBuilder.cs`, `Views/RunViewModel.cs`, `Shell/ShellViewModel.Docker.cs`, `Shell/ShellViewModel.cs`; tests `LocalImageApplicationTests.cs`, `LocalImageRunBindingTests.cs`, existing `SaveCoordinatorTests.cs`.

**Interfaces:** `LocalImageApplication(LocalImageSettingsStore store, OperationRegistry registry, string dockerExecutable)`; `Task<LocalApplyResult> ApplyAsync(LocalBuildTarget target, LocalImageBuildResult built, DocumentSet documents, EnvironmentWorkspace environment, CancellationToken ct)`; `SaveCoordinator.SaveOnlyAsync(DocumentSet documents, IReadOnlySet<string> lockedPaths, IReadOnlySet<string> selectedPaths, CancellationToken ct)`; existing constructors of shell/run/command creation accept the same optional injected `LocalImageSettingsStore` (production default user directory, tests isolated directory).

Целевое сохранение разбивается на внутренние методы того же `SaveCoordinator`: `Task<string> PrepareOnlyAsync(DocumentSet documents, IReadOnlySet<string> lockedPaths, IReadOnlySet<string> selectedPaths, CancellationToken ct)` записывает существующий recovery package и возвращает путь; `Task<SaveResult> WritePreparedAsync(DocumentSet documents, CancellationToken ct)` пишет только подготовленные файлы без архивирования; `Task CompletePreparedAsync(DocumentSet documents, CancellationToken ct)` проверяет desired и архивирует. Обычный `SaveOnlyAsync` последовательно вызывает их; применение удерживает журнал до committed. Для восстановления используется существующий `RestoreAsync` с проверкой before/desired. При уже незавершённом чужом recovery package новый prepare отклоняется, не объединяет операции.

- [x] Тесты `DefaultProfileResolvedBeforeOpeningRun`, `ProfileChangeCannotRetargetApply`, `OtherDirtyDocumentsAreNotSaved`, `InheritedExecutorKeepsTypeMountsEnvAndOtherProfiles`, `SharedImageVariableDoesNotChangeOtherProfiles`, `SameTagSaveFailureRestoresPreviousTagAndImageId`, `RestartAfterEachApplyPhaseReconcilesBeforeRun`, `LeaseHeldThroughApplyAndRecovery`, `RecoveryConflictIsUnknownNotSuccess`, `LocalValidateAndRunWorkWithoutLegacyFile`, `ExternalImageChangeIsRecordedInLocalStore`. Для mutation-тестов использовать фальшивый процессный Docker-клиент/существующую probe-инъекцию и управляемый сбой `SaveCoordinator`. Пересоздавать store/реестр после каждой фазы, особенно между promotion тега и сохранением ожидаемого ID; внешнее изменение до восстановления должно дать unknown, а не потеряться.
- [x] Запустить соответствующие фильтры до FAIL.
- [x] На старте «Собрать» получить профиль из существующего `Run.EffectiveProfileName`, иначе из действующего разрешения default-конфигурации; заморозить project/config/profile, исходные хеши файлов, endpoint/fingerprint/Engine ID и прежний final image ID в полях `LocalBuildTarget` и его `Owner.FileHashes`. Смена выбора не изменяет target. Эти дополнительные данные не считаем уже существующими полями `OperationSnapshot`/`OperationRecord`.
- [x] `SaveOnlyAsync` возвращает существующий `Task<SaveResult>`, переиспользует проверку конфликтов, recovery journal и атомарные записи, но включает **только явно выбранные файлы**, не помечает сохранёнными другие черновики. Dirty/conflicting целевой документ не перезаписываем; выдаём частичный результат без нового диалога. При общей переменной образа не меняем её для соседей: если выбранный профиль наследует top-level executor, копируем **весь эффективный Docker executor** в `profiles.<name>.executor`, сохраняя `type`, env, mounts, extra_hosts и остальные параметры, затем меняем только image. Собственный профильный executor изменяем на месте; top-level — только для действительно общего профиля. Тест с двумя наследующими профилями должен пройти Rust validate и сохранить параметры/образ соседа. Нативный executor не превращаем в Docker.
- [x] Перед применением повторно сверить исходную привязку/Engine/хеши. **До первой мутации** записать `LocalApplyCheckpoint`: target, old final ID, candidate ID, previous/desired binding и ссылку на существующий зашифрованный recovery journal целевых файлов. Порядок: `prepared` → заменить tag → `promoted` → целевая запись YAML → запись новой binding → `committed` → архивирование recovery и снятие checkpoint/резервации. Фаза фиксируется атомарно; данные before/after журнала не архивировать раньше committed. Для этого узко расширить существующий `SaveCoordinator` внутренними prepare/commit/reconcile методами, не вводить второй журнал или планировщик. При любой частичной ошибке восстановить только собственные изменения и прежний тег/привязку; `rolling-back` фиксируется до восстановления. При гонке/неподтверждённом восстановлении — unknown с сохранением блокировок. После рестарта сначала сверить checkpoint, завершённость процесса, реальные tag/ID и before/after целевых файлов; до согласования не выдавать `DockerExpectation` и не разрешать новый run/удаление. Чужие изменения не перезаписывать; наличие тега само по себе не доказывает успех.
- [x] `CommandBuilder` при существующей локальной привязке берёт `DockerExpectation` из нового store и передаёт прежние CLI-флаги `--docker-context`, `--expected-docker-endpoint`, `--expected-docker-image-id`. Только если локальной привязки нет — сохраняется старый Legacy-путь для не переведённых сценариев. Продолжение/clean используют идентичность исходного запуска, не новую выбранную цель. Обработчик «образ обновлён вне GUI» обновляет новый store, если исходная привязка оттуда, не воссоздаёт `docker.json`.
- [x] Инициализацию `DockerSettings`/`BindDockerAsync` сделать отложенной до открытия Legacy; она не читает и не создаёт `docker.json` ради нового локального режима и не перезаписывает `Run.DockerContext`. Остальные локальные CLI-пути, наблюдение результатов и история не переписываются.
- [x] Получить PASS, прогнать `CliClientTests`, `DocumentSaveTests`, `RunViewModelTests` с изолированным user store. Коммит `feat: bind local server images to existing project runs`.

## Task 4: Цель «Текущий ПК» и общий мастер состава

**Files:** Create `Views/ServersView.Local.cs`, `Views/ImageCompositionView.cs`; modify `ServersView.xaml(.cs)`, `ServersView.ImageBuild.cs`, `Shell/ShellViewModel.Servers.cs`, `Shell/ShellViewModel.cs`; tests `CurrentPcServersViewTests.cs`, existing `RemoteNavigationTests.cs`, `RemoteImageProgressTests.cs`.

**Interfaces:** встроенная `ServerTargetChoice(string Name, ServerProfile? Profile)` (локальная цель — `Profile=null`, не SSH-профиль); `ImageCompositionView(RemoteImageInputs? saved, bool showServerPaths)` с `RemoteImageInputs ReadInputs()` и событием `Changed`; `ServersView.ShowLocalCardAsync(CancellationToken ct)`, `ServersView.ShowLocalImageBuildAsync(CancellationToken ct)`; модель локальной сессии использует store/реестр задач 1–3.

- [x] Тесты `CurrentPcIsFirstAndInitialTarget`, `ProjectChangeResetsCurrentPc`, `NoProjectDisablesMutations`, `SelectingCurrentPcDisconnectsSshWithoutCancellingRemoteBuild`, `SidebarUsesExistingLocalHistoryAndRun`, `LocalCardHasNoSshCiOrUpdateActions`, `CompositionModesAndPathsMatchSshWithoutServerRows`, `BuildLocksOnlyExistingConflictingActions`.
- [x] Запустить `CurrentPcServersViewTests|RemoteNavigationTests` до FAIL; проверить existing SSH-форма до извлечения общих полей, чтобы закрепить её текущий вид/поведение.
- [x] Выделить только поля состава из текущего мастера в `ImageCompositionView`; решения о выполнении и записи настроек остаются в конкретных локальном/SSH-обработчиках. В локальном режиме сохранять только ПК-пути; нет server summary, передачи SSH и поля offline-сервера. «Оставить текущий» доступен только с сохранёнными пригодными входами; смена режима оставляет текущие пути/версии.
- [x] Локальная карточка использует startup-версию соседнего CLI, task 2 Desktop probe, текущий image preference и кнопки «Образы», «Обновить CI-образ», «История», «Запуск». До проекта список виден, действия отключены. При смене цели вызвать существующее отключение SSH; после смены проекта сбросить локальные видимые данные старого проекта, не удаляя его записи.
- [x] В рабочем сеансе выбор цели сохраняется между разделами, но не делает сохранённый SSH-сервер стартовым после перезапуска. Завершение фоновой операции старой цели не перерисовывает текущую карточку. Локальная операция не вызывает `SetConnectedWorkspace` и не включает зелёную SSH-точку.
- [x] Переименовать **только отображаемую** секцию №5 в «Docker (Legacy)», не менять номера/маршрутизацию существующих разделов. Не удалять старые controls и файлы.
- [x] PASS текущих и SSH-навигационных тестов. Коммит `feat: expose current PC image wizard in Servers`.

## Task 5: Локальный список образов, получение и удаление

**Files:** Create `Docker/LocalImageCatalog.cs`, `Docker/LocalRegistryCatalog.cs`; modify `Docker/DockerClient.cs`, `Views/RegistryPullView.cs`, `Views/ServersView.Local.cs`; tests `LocalImageCatalogTests.cs`, `LocalRegistryCatalogTests.cs`, existing `RegistryPullViewTests.cs`.

**Interfaces:** `LocalImageCatalog(string executable, OperationRegistry registry, LocalImageSettingsStore store)`; `ListAsync(OperationSnapshot owner, LocalDesktopInfo desktop, CancellationToken ct) -> Task<IReadOnlyList<ServerImage>>`, `PullAsync(owner, desktop, string reference, ct) -> Task<DockerImage>`, `RemoveAsync(owner, desktop, string reference, string expectedId, ct) -> Task`, `LoginAsync(owner, desktop, string registry, string user, string password, ct) -> Task`. `LocalRegistryCatalog.ListRepositoriesAsync(string registry, CancellationToken ct)` и `.ListTagsAsync(string registry,string repository,ct)` возвращают списки строк; local Docker config/helper credentials не включаются в эти публичные параметры и логи.

- [x] Тесты `LocalListIncludesSizePlacementAndCreatedTimes`, `ActiveBindingContainerAndOperationProtectDeletion`, `SameIdOnOtherEndpointDoesNotAuthorizeRemoval`, `ChangedTagOrEngineStopsDelete`, `PullUsesLocalContextAndNoPostPush`, `PasswordUsesStdinAndIsMasked`, `CatalogUsesDesktopCredentialsAndManualImageEntryStillWorks`.
- [x] Run filters `LocalImageCatalogTests|LocalRegistryCatalogTests|RegistryPullViewTests` до FAIL.
- [x] List/inspect выполняются существующим `DockerClient`; дополнить локальные метаданные Size/Created/Metadata.LastTagTime, используя те же значения/подписи, что в `ServerImage.MetadataLabel`. Удаление — только без force/prune, с повторной проверкой tag→ID/Engine и занятости контейнерами, active operations и привязками текущего проекта; ошибки дают понятное сообщение, список не удаляет строку оптимистически.
- [x] Pull — существующий `DockerOperation.PullAsync`; не назначает загруженный образ автоматически рабочим, нет новой кнопки применения. Registry login — `docker login --password-stdin` в локальный Docker config/helper. Не используем серверный путь config и не сохраняем registry password в local-images JSON.
- [x] `RegistryPullView` получает вторую конкретную local-конфигурацию через простые callbacks (list repositories/tags, login, pull); убрать из текста локальной формы «на сервере». SSH-конструктор сохраняет прежнее поведение. Native Registry V2 клиент на `HttpClient` использует разрешённые текущие helper/identity-token/basic/bearer механизмы и пагинацию; ручное имя/тег работает при недоступном catalog API. Не требовать Python на Windows и не запускать SSH ради списка.
- [x] Верхняя/нижняя кнопки «Назад», выделение рабочей привязки, нет «Использовать в GitLab». При ошибке pull/login/delete остаётся прежний список/рабочая привязка. PASS, коммит `feat: manage Desktop images from Servers`.

## Task 6: Прогресс, уведомления и повторное открытие операции

**Files:** Modify `Views/ServersView.Local.cs`, `RemoteImageBuildProgressView.cs`, `ServersView.Feedback.cs`, existing `OperationRegistry` integration; tests `CurrentPcImageProgressTests.cs`, `OtherViewsScrollTests.cs`.

**Interfaces:** `LocalBuildProgress` → существующая форма прогресса; `LocalImageBuildResult`/`LocalApplyResult` → существующее уведомление/итог. Отдельный сервис уведомлений или новый планировщик не создаются.

- [x] Тесты `LocalProgressHasNoSshTransferStage`, `ElapsedAdvancesAndFinalDurationStops`, `PercentOnlyWithKnownTotal`, `BackgroundRefreshDoesNotDisableViewOrMovePage`, `ReopeningBuildDoesNotLaunchAnotherProcess`, `DetachedUnknownOperationCannotBeReportedAsReady`.
- [x] Run filters `CurrentPcImageProgressTests|OtherViewsScrollTests` до FAIL.
- [x] Добавить в существующую форму только конкретный локальный набор этапов: проверка файлов, подготовка контекста/runner, Docker-сборка, проверка/применение. Показываем итоговый комбинированный тег, не candidate GUID; прошедшее/итоговое время; не вычисляем общий процент из числа Docker-команд. Не дублируем этап над/под полосой.
- [x] По снимку существующего OperationRegistry повторное открытие наблюдает ту же операцию. Закрытие окна наблюдения не удаляет занятые файлы/образы; после неопределённого исхода сборку не перезапускаем автоматически. Успех уведомляется один раз на ID операции, ошибка остаётся до закрытия. Автопрокрутка включена и двигает только журнал.
- [x] PASS и коммит `feat: show current PC image build progress in Servers`.

## Task 7: Приёмка и стандартный релиз

**Files:** Create `CurrentPcImageWorkstationTests.cs` (Category=Workstation), extend relevant regression tests; create `docs/superpowers/reviews/2026-11-29-current-pc-server-images.md`. Не менять README пользователя ради этой задачи.

- [x] Подготовить отдельный тестовый проект и изолированный `%USERPROFILE%/.v8-ci` override в fixture; не использовать рабочий `v8_ci_gitlab`/`sppr_gitflic` как записываемый стенд. Живые SSH/CI не изменяем и не запускаем. Предварительно сохранить идентичность локального Docker Engine.
- [x] Прогнать чистую матрицу `dt+EDT`, `dt без EDT`, `1CD+EDT`, `1CD без EDT` на реальном Desktop. Проверить скачивание runner на ПК, готовый Linux runtime, копию базы и реальное чтение конфигурации. Тег с теми же версиями заменить повторно; проверить старый тег/ID при инъекции ошибки записи профиля.
- [x] Через существующий локальный «Запуск» выполнить контрольный запуск на тестовом проекте с образом нового мастера; увидеть результаты, CLI и этапные логи в локальной истории. До/после удалить или изменить только тестовый Legacy `docker.json`: новый режим, validate/run/clean и ожидаемый ID должны продолжить работать. Убедиться, что запрещённый Legacy `postPush`-fixture не исполнялся.
- [x] WPF STA-прогоны при 1024, 1380, 2500 px: карточка, состав, прогресс, список образов, уведомления/прокрутка. Снимки с `RenderTargetBitmap` допустимы; Desktop Computer Use/`mcp__cua_repl` не использовать без отдельного прямого разрешения пользователя.
- [x] Выполнить `dotnet test gui/V8Ci.Gui.Tests -c Release --no-restore --filter 'Category!=Workstation&Category!=Packaging'`. Затем штатный фильтр новых Workstation-тестов с задокументированными входами; failures не выдавать за успех из-за отсутствия стенда. В отчёт — команды, результаты, Engine и непроверенные сценарии.
- [x] После последнего кода — независимое ревью Sol High и исправление найденных ошибок. `git diff --check`; коммит завершённого этапа. Не пушить без запроса пользователя.
- [x] Убедиться, что пользовательский GUI закрыт; иначе сообщить о блокировке и не останавливать процесс. Запустить из корня `.\build-release.ps1`; без альтернативного каталога. Затем задать `V8CI_GUI_PUBLISH_DIR=build/release/windows` и прогнать `Category=Packaging` (ожидается 5/5), сверить SHA-256 для Windows GUI/CLI, Linux GNU/musl и наличие ZIP версии из Cargo.toml.
- [x] В отчёте явно отметить: локальные сборка/запуск/история проверены, Legacy сохранён, SSH не изменён, четыре варианта состава покрыты, файлы дистрибутивов/секреты не попали в Git. Статус плана пометить выполненным только после реальных проверок и релиза.

## Соответствие спецификации и порядок

Задача 1 закрывает пользовательское хранилище и однократный импорт; задача 2 — Desktop и проверенный состав; задача 3 — существующий локальный запуск и согласованную замену; задача 4 — выбор цели, карточку, мастер и Legacy-название; задача 5 — образы/registry; задача 6 — прогресс/восстановление наблюдения; задача 7 — все 12 критериев приёмки и релиз. Выполнять последовательно 1 → 2 → 3 → 4 → 5 → 6 → 7; до задачи 7 пользовательские проекты не используются как тестовая среда, а в задаче 7 используются только отдельные fixtures.

## Ревью плана

29.11.2026 выполнены три прохода GPT-6.1 Sol High. Первые два — независимые проверки с чтением текущего кода; третий — повторная сверка исправленного плана со спецификацией.

1. **Контракты и восстановление.** Найдено, что одного `PendingOperationId` недостаточно после перезапуска. Добавлены устойчивый checkpoint с прежним/желаемым состоянием, существующий зашифрованный RecoveryJournal, порядок фиксации и тест нового экземпляра после каждой фазы.
2. **Наследование профиля.** Запись одного поля image могла создать executor без type либо потерять mounts/env. Теперь наследуемый Docker executor копируется целиком; добавлен тест двух профилей и проверка Rust validate.
3. **Длительность блокировки.** Независимая проверка выявила, что обычный BuildAsync освобождает ресурсы до применения. План использует BuildReservedAsync, единую внешнюю резервацию и callback применения; освобождение — после финальной проверки либо подтверждённого восстановления.

Третий проход подтвердил закрытие всех трёх замечаний; оставшихся существенных ошибок или противоречий спецификации не обнаружено. Самопроверка покрытия: все 12 критериев приёмки распределены по задачам, новые типы/контракты согласованы, Legacy остаётся отдельным. Это ревью документов, не подтверждение работающей реализации: код и живые сборки ещё не менялись.

## Исполнение · 29.11.2026

- Задачи 1–6 реализованы; коммиты по этапам в текущей ветке, push не выполнялся.
- Общий GUI-прогон после подключения карточки и registry: 1174/1174 (`full-suite-current.log`). Новые проверки контекста/восстановления и SSH входят в отдельные прогоны; журналы в `.superpowers/sdd/2026-11-29-current-pc-server-images/`.
- WPF-форма проверена при 1024/1380/2500 px, снимки в `build/current-pc-ui`. Реальная SSH-регрессия на 192.168.1.43 прошла: повторная передача 0 байт, повреждённый кэш восстановлен.
- Задача 7 завершена: матрица Desktop 4/4, контроль локального запуска/истории/очистки 3/3, независимое ревью и стандартный release проверены; итог ниже.
- Первая реальная dt/no-EDT сборка проверила содержимое образа; применение не произошло из-за неканонического пути в тестовом snapshot (смешанные `/` и `\`). Fixture исправлен на `documents.ConfigurationPath`; исправленный контрольный прогон завершился 4/4, история первой ошибки сохранена в отчёте.

## Итог приёмки · 29.11.2026

Задача 7 завершена. Общий GUI-прогон 1187/1187, целевые проверки после финальных исправлений 29/29, реальная матрица Desktop 4/4, замена того же тега 1/1, контроль запуска/истории/очистки 3/3, Packaging 5/5. Windows EXE, Linux GNU/musl, четыре суммы и стандартный ZIP сформированы и проверены. Независимое ревью Sol High после последнего кода не оставило существенных замечаний.

Ограничения и результаты прежних неуспешных прогонов сохранены в `docs/superpowers/reviews/2026-11-29-current-pc-server-images.md`; большая 501899264-байтная 1CD не выдана за успешно проверенную. Исходные рабочие проекты и настройки пользователя не менялись, SSH-регрессия проверена на отдельном тестовом пути. Desktop Computer Use не использовался. Коммиты выполнялись по этапам, push не выполнялся.
