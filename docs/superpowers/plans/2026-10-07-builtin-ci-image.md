# Встроенная пересборка CI-образа — Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal:** Пользователь пересобирает эквивалент образа `build-otus_JenkinsExample_EDT-ci.cmd` средствами GUI, без внешних скриптов, Git Bash и каталога onec-images.

**Architecture:** Новый способ `components` использует готовые Docker-образы платформы и EDT и встроенный многостадийный Dockerfile. C# подготавливает изолированный контекст и исходную базу, существующий DockerOperation выполняет сборку и inspect, ImageApplication применяет проверенный ref к выбранному профилю. Старые способы остаются совместимыми.

**Tech Stack:** WPF/.NET, System.IO, System.Formats.Tar, существующие CliClient/OperationSnapshot/DockerOperation, Docker BuildKit, установленная Windows-платформа 1С для DumpIB.

**Spec:** Согласованный сценарий пользователя в этой беседе; контракт и приёмка ниже. Эталон: `F:/1C/Projects/RT_VT/onec-images/src/build-ci.sh`, `src/ci/Dockerfile`, `scripts/prepare_base_dt.sh`; эти файлы изучаются при разработке, но не становятся runtime-зависимостью.

## Global Constraints

- Текущая ветка `feature/07_gui_windows`, версия из Cargo.toml; без тегов, публикации и автоматической замены рабочего exe.
- Docker — настройки; запуск пересборки только в «Запуск / Подготовка образа Docker».
- Никаких зависимостей от внешних .cmd/.ps1, Git Bash или onec-images для нового способа.
- Универсальные версии, пути и имена: OTUS только приёмочный пример, не значения по умолчанию.
- Не изменять исходную базу и конфигурацию работающей CI; отмена затрагивает только собственную операцию.
- Пароли не записывать в docker.json, Dockerfile, build args, общий журнал или импортируемые публичные данные. Использовать существующее защищённое хранилище параметров.
- Применять CI_IMAGE только после успешной сборки и inspect в том же Docker context, к зафиксированному проекту/профилю; при изменении файлов использовать существующий конфликтный контроль.
- Не выполнять docker system prune и push. Сохранить кеш между пересборками; «Без кеша» отключает кеш всех стадий текущего Docker build, включая runner; tooltip явно объясняет это.

## Контракт и приёмка

В Docker появляется способ «Из образов 1С и EDT»: две полные ссылки на компонентные образы, репозиторий/revision v8-runner, исходная база (каталог файловой ИБ либо готовый файл .dt/1Cv8.1CD), формат результата file/server, путь Windows 1cv8.exe с автообнаружением, параметры доступа к исходной базе, итоговая ссылка образа. Расширенные параметры свёрнуты. После сохранения повторное открытие восстанавливает все несекретные настройки.

Компонентные образы можно использовать из локального Docker; отсутствующие получать через выбранный context. Полная пересборка самих компонентных образов из дистрибутивов остаётся отдельным существующим способом, не скрытым эффектом кнопки пересборки CI-образа. Поле версии платформы задаётся явно и проверяется в выбранном компоненте; автоматическое определение допускается только по подтверждённым метаданным.

Перед сборкой компоненты inspect/pull выполняются в выбранном context. RepoDigest используется для FROM, если доступен; для local-only создаётся уникальный operation alias на подтверждённый image ID, build без --pull. Перед и после build alias проверяется; при несовпадении результат не применяется. Сборка всегда идёт под уникальным candidate tag. Только после успешного iid/inspect и runtime smoke candidate продвигается в заданный итоговый tag через docker image tag и повторный inspect. Отмена docker.exe не доказывает остановку daemon: при неопределённом исходе candidate сохраняется для диагностики, target tag и CI_IMAGE не меняются.

Одна регистрация операции резервирует candidate и итоговый target resource key до окончания smoke/promotion/inspect; не освобождать lease сразу после build. До promotion сохраняется прежний target image ID в несекретной recovery записи. Если tag уже выполнен, но inspect/отмена не подтвердили исход, CI_IMAGE не применяется; восстановить прежний target только если он всё ещё указывает на собственный candidate ID. При отсутствии старого target удалить только собственный alias. При невозможности доказать состояние — «результат продвижения неизвестен», удержать reservation и показать восстановление/проверку вместо ложной гарантии неизменённого target. Recovery тест проверяет crash между tag и inspect.

Максимальный payload — 16 GiB, как в DockerBuildRequest. Preflight проверяет размер исходного файла, после DumpIB — размер результата; слишком большой .dt отклоняется до build. Восстановленная после перезапуска GUI операция не считается успешно завершённой без подтверждённого исхода. Если активный CI резервирует проект/целевой tag, GUI предлагает дождаться завершения: подтверждение не обходит registry блокировку. Непосредственно перед promotion target inspect должен совпасть с сохранённым прежним ID (или подтверждённым отсутствием); внешняя смена target останавливает promotion. Docker не предоставляет атомарный compare-and-swap tag: вне кооперирующих GUI клиентов остаётся узкое окно между inspect/tag, которое показывается как ограничение и проверяется повторным inspect.

Для server из каталога ИБ запускается Windows DESIGNER /DumpIB и проверяется непустой .dt; готовый .dt просто копируется. Для file принимается 1Cv8.1CD или каталог с ним. При занятости/ошибке/отмене база не применяется. Snapshot файлов и изолированный контекст предотвращают изменение входов сборки после подготовки. Пользователь обязан обеспечить доступную для копирования/выгрузки исходную базу; GUI не завершает чужие сеансы.

Итоговый образ содержит платформу, EDT, собранный Linux v8-runner, один seed payload, необходимые библиотеки GUI/Xvfb, entrypoint и окружение эталона. Права seed 0600:999:999. Совместимость проверяется запуском v8-runner --version, 1С и EDT проверками внутри контейнера и CI на приёмочном проекте. Не заявлять эквивалентность до реальной проверки.

Однократный импорт параметров старого .env — явная кнопка «Импортировать параметры сборки…», только разбор данных, без выполнения файла. Переносит ссылки образов, версии, runner revision/repository, seed path/mode, имя итогового образа; пользователь видит черновик перед сохранением. Для относительных путей явно выбирается прежний рабочий каталог onec-images (по умолчанию каталог .env, если файл лежит в корне); GUI показывает разрешённый абсолютный путь. Учётные данные переносятся исключительно в защищённую workspace. Неподдерживаемые параметры выводятся списком, не теряются молча.

Импорт использует отдельный ограниченный parser legacy env: unquoted/single/double quotes, комментарии, буквальные Windows backslash (пример `"C:\Program Files\1cv8\...\1cv8.exe"`). Не применять escape правила существующего EnvDocument к shell env, не исполнять expansion/source/eval. Отвергать неоднозначные multiline, substitutions и control chars. Конкретный mapping тега: ONEC_VERSION + `_` + EDT_VERSION + CI_SUFFIX + (`_dt` при ServerMode1C=true); явно заданный пользовательский тег сохраняется после подтверждения импорта.

Подготовленный контекст с seed удаляется автоматически после доказанного завершения собственных процессов при успехе/ошибке/отмене. При неизвестном daemon outcome сохраняется в закрытом каталоге операции с предупреждением и доступной штатной ручной очисткой после проверки; startup recovery не удаляет контекст активной/неизвестной операции. Копии баз не должны накапливаться незаметно.

Контекст components хранится в LocalApplicationData/v8-ci/docker-operations/<operation UUID> с ACL текущего пользователя и SYSTEM; в репозитории только несекретные настройки/рецепт, без seed. Reparse-point проверки до создания/записи/очистки. Подготовка, build и promotion регистрируются в OperationRegistry; OperationRecovery распознаёт SeedPreparation, сверяет PID+creation time+exe hash и сохраняет lease/context при недоказанном завершении.

После подтверждённого promotion/известной ошибки удалять только созданные этой операцией component aliases/candidate tags при совпадении ID/context, без force/prune; конечный tag не трогать. При unknown сохранять aliases до проверки. Совпадение прежнего и нового image ID при полностью кешированной успешной сборке допустимо: доказательство успеха — exit0, iidfile именно этой операции, совпадение iid с candidate/target и проверенный runtime, а не обязательная смена ID.

## Review Focus

- Пути с пробелами/кириллицей и пароли со спецсимволами: ArgumentList и редактирование журналов, не shell-конкатенация.
- Выбранный профиль/проект меняется во время подготовки: результат остаётся связан с исходным snapshot.
- Каталог исходной базы занят, файл пуст, платформы нужной версии нет: понятная ошибка до Docker build, сохранение CI_IMAGE.
- Отмена/ошибка на каждом этапе: завершён собственный процесс, не удалены чужие каталоги/контейнеры, не применяется образ.
- Повторная сборка одного тега и смена Docker context: проверяется image ID из iidfile именно этой успешной операции и context fingerprint; совпадение с прежним ID допустимо при кешировании.

## File Structure

- Modify `Docker/DockerBuildSettings.cs`, `Views/DockerBuildForm.cs`: параметры нового способа, сериализация через существующий документ.
- Modify `Docker/ImageSettings.cs`, `Configuration/DockerSettingsFields.cs`: whitelist component полей и перенос путей при копировании проекта; предыдущий формат сохранён.
- Create `Docker/ComponentImageRecipe.cs`: генерация рецепта и snapshot входов; reuse BuildContext/RecipeBuilder validations.
- Create `Docker/SeedPreparation.cs`: обнаружение Windows-платформы, копирование/выгрузка seed через CliClient.
- Modify `Execution/OperationModels.cs`, `CliClient.cs`: отдельный тип SeedPreparation с процессной отменой вместо CLI JSON; существующие Run/Continue сохраняют протокольную отмену.
- Modify `Execution/OperationRegistry.cs`, `OperationRecovery.cs`: lease всех стадий, обе ссылки Docker, recovery Designer и promotion, приватный контекст.
- Modify `Docker/DockerClient.cs`, `DockerOperation.cs`: операции aliases/promotion и runtime smoke кандидата с ограниченным таймаутом, выбранным context и собственной регистрацией.
- Create `Assets/Docker/components.Dockerfile.template`: встроенная композиция и сборка runner; entrypoint отдельный встроенный ресурс на основе эталона.
- Modify `Views/DockerViewModel.Build.cs`, `DockerBuildView.xaml`, `DockerBuildView.xaml.cs`: UI и маршрутизация сборки.
- Modify `Views/DockerViewModel.Parameters.cs`: явный импорт env в новый способ с использованием существующей protected workspace.
- Create `Docker/LegacyBuildEnvImport.cs`: безопасный data-only parser и mapping legacy env; не менять parser рабочих env файлов.
- Tests `DockerComponentTests.cs`, `DockerSeedTests.cs` и существующие DockerViewTests/OperationTests; workstation приёмка отдельно.

### Task 1: Настройки и компактная форма

**Interfaces:** DockerBuildSettings получает ComponentPlatformImage, ComponentEdtImage, DesignerPath; versions для components хранятся в `components.onecVersion`/`components.edtVersion`, пустые defaults, Snapshot(method=components) переносит их в OnecVersion/EdtVersion без legacy fallback. Ref keys `components.platformImage`/`components.edtImage`, executable `components.designerPath`; existing SeedPath/SeedMode/RunnerRepository/RunnerRevision/Registry/Repository/Tag повторно используются. Method=`components`.

- [x] Написать тест `ComponentsSettingsRoundTrip`: сохранение/перечитывание всех полей, старые docker.json загружаются без миграционного сброса; секретов нет в JSON.
- [x] Запустить `dotnet test gui/V8Ci.Gui.Tests --filter ComponentsSettingsRoundTrip`, зафиксировать FAIL.
- [x] Добавить настройки, способ «Из образов 1С и EDT», группы «Компоненты», «Исходная база», «Итоговый образ». Не показывать дистрибутивы или поля внешнего скрипта. Новые component-version поля пустые до ввода/импорта, не наследуют OTUS defaults. Обновить Mode whitelist/IsOwnMode/IsComponentsMode/CanBuild/CanGenerate, reload notifications, Snapshot и UI обработчики. Автогенерация тега не перезаписывает явно заданный тег.
- [x] Добавить выбор файла или папки для исходной ИБ, отдельный folder picker для components. Проверить PASS и WPF layout при 1024x720 и 1366x768; поля/кнопки доступны через единственную прокрутку.
- [x] Commit `feat(gui): configure CI images from component images`.

### Task 2: Подготовка seed и обнаружение платформы

**Interfaces:** `SeedPreparation.PrepareAsync(OperationSnapshot owner, DockerBuildSettings settings, string ownedDirectory, CancellationToken ct)` возвращает путь payload и проверенные входные hashes; вывод передаётся в существующий поток операции. `FindDesigner(string version, string explicitPath)` возвращает подтверждённый executable либо диагностическую ошибку.

- [x] Тесты `FileSeedCopiedWithoutSourceChanges`, `ServerSeedUsesDumpIBArgumentList`, `DesignerMissingOrVersionMismatch`, `CancelDumpDoesNotApplyOrDeleteSource`, `RestartDuringDumpKeepsProcessLeaseAndPrivateContext`: пути с кириллицей/пробелами, пустой .dt, exit!=0, пароль скрыт, чужой процесс не останавливается.
- [x] Запустить фильтр `DockerSeedTests`, подтвердить FAIL.
- [x] Реализовать копирование и DumpIB через CliClient/OperationSnapshot с таймаутом 30 минут, отдельным OperationKind.SeedPreparation, Kill только своего Process с entireProcessTree:true при отмене, ожиданием выхода и редактированием stdout/stderr и designer.log. Нельзя писать JSON cancel в stdin Designer. Автопоиск по установленным каталогам 1С и PATH, соответствие запрошенной версии, ручное переопределение. Контекст только внутри собственного каталога операции; payload без файлов лицензий/паролей. Проверить лимит 16 GiB на входе и после выгрузки.
- [x] Запустить фильтр, подтвердить PASS.
- [x] Commit `feat(gui): prepare seed databases for Docker images`.

### Task 3: Встроенный Dockerfile и жизненный цикл сборки

**Interfaces:** `ComponentImageRecipe.PrepareAsync(OperationSnapshot owner, DockerBuildSettings settings, CancellationToken ct)` возвращает prepared context, source hashes, build arguments и owned-directory disposal; DockerBuildRequest и DockerOperation.BuildAsync остаются точкой запуска.

- [x] Тесты `ComponentsRecipeMatchesRuntimeContract`, `ComponentsBuildUsesSelectedContext`, `CancelledBuildKeepsImageReference`, `SameTagRequiresSuccessfulBuildAndInspect`, `InputsCannotChangeAfterSnapshot`, `ComponentVersionOrLayoutMismatchStopsBeforeSeed`, `CompletedContextRemovedButUnknownRetained`, `TargetTagReservedThroughPromotion`, `PromotionInspectFailureRollsBackOnlyOwnTag`, `CrashAfterPromotionKeepsReservation`. Проверить отсутствие onec-images/pwsh/bash.exe в host invocation, отсутствие секретов и лишних seed-файлов, uid/gid 999 и mode0600.
- [x] Запустить фильтр `DockerComponentTests`, подтвердить FAIL.
- [x] Встроить многостадийный Dockerfile: platform/EDT из подтверждённых immutable ref/operation aliases, Linux runner из HTTPS репозитория и revision, runtime пакеты/entrypoint эталона (включая EXCP/CONN технологический журнал в /v8-ci-run), seed tar с явными правами через System.Formats.Tar. Ref и версии подставлять только после валидации непосредственно в Dockerfile; BuildArguments использовать лишь существующие разрешённые ключи runner/metadata. Добавить тест FreezeFilesAsync с реальным components request. Очистить лишние platform docs/ExtDst как эталон, не копировать дистрибутивы в слои. Обновление компонентов только при явном флаге PullBase до фиксации aliases/digests.
- [x] Подключить в BuildAsync существующий контроль dirty/conflicts, журнал, отмену и inspect. Candidate tag, component identity checks, runtime smoke, затем promotion/inspect и только затем ImageApplication. Фиксировать project/profile/context/image ID; никакого автоматического CI запуска. Диагностика нового способа сообщает конкретный этап/ошибку без общей подсказки про дистрибутивы. Для nonzero/отмены/неизвестного daemon outcome promotion запрещён.
- [x] Выполнить фильтр PASS, проверить ошибки недоступного component ref и отсутствие обновления CI_IMAGE при них. Preflight inspect/pull, version labels и runtime/layout проверки обеих компонентных баз выполняются до долгой DumpIB; неизвестные/несовпадающие версии показываются как ошибка, не угадываются.
- [x] Проверить `ActiveCiBlocksTargetRebuildWithoutOverride` и `ExternalTargetChangeStopsPromotion`: блокировки не обходятся; внешний target не перезаписывается при несовпадении pre-promotion inspect.
- [x] Commit `feat(gui): build CI images without external scripts`.

### Task 4: Импорт существующего проекта

**Interfaces:** `ImportComponentParametersAsync(string envPath, string workingDirectory, CancellationToken ct)` использует новый `LegacyBuildEnvImport` parser и protected build workspace, возвращает список неподдерживаемых ключей и черновики; Save остаётся общей точкой записи. Рабочий каталог выбирается явно в UI, чтобы относительные пути не зависели от расположения перенесённого .env.

- [x] Тесты `ImportOtusParametersAsDraft`, `ImportSecretsNotInDockerJson`, `ImportDoesNotExecuteEnv`, `ImportPreservesCustomTagAndReportsUnknownKeys`, `ImportWindowsBackslashesAndRelativeSeed`; fixture реального env без секретов, точный server tag `8.5.1.1522_2026.1.2_dt`, CI_SUFFIX. Shell expressions не исполняются.
- [x] Запустить фильтр, подтвердить FAIL; затем реализовать явную кнопку импорта. `ServerMode1C=true` означает server seed; BASE_IB_PATH разрешается относительно выбранного прежнего рабочего каталога, refs строятся из namespace и версий. NO_CACHE/REBUILD/PUSH/PRUNE имеют явную диагностику соответствия новому способу.
- [x] Проверить PASS; импортировать приёмочный .env только в черновик/изолированный fixture, не менять рабочий проект без необходимости.
- [x] Commit `feat(gui): import existing CI image build settings`.

### Task 5: Интеграционная приёмка и документация

- [x] Полный `dotnet test gui/V8Ci.Gui.Tests/V8Ci.Gui.Tests.csproj --filter 'Category!=Workstation'`; все подходящие тесты PASS, старые способы не регрессируют.
- [x] Собрать отдельный candidate через tools/publish-gui.ps1; Packaging тесты с V8CI_GUI_PUBLISH_DIR=candidate. Стандартный exe пока не заменять.
- [x] Проверить текущие процессы/активные CI; реальную сборку выполнять отдельным acceptance тегом, не менять рабочий CI_IMAGE. Если активные операции используют исходную базу, ждать их завершения и продолжать независимые проверки.
- [x] Реальная приёмка OTUS: Windows DumpIB из build/ib_extend, Docker component build, inspect payload/версий/entrypoint; затем две реальные штатные CI pipeline для file и server на отдельных конфигурациях/результатах. Проверить тестовые отчёты, Xvfb, conf.cfg/logcfg.xml и tech-log на хосте. Не запускать конкурирующее выполнение на общей серверной базе; использовать изоляцию штатного CLI.
- [x] Измерить длительность и размер/слои нового образа, сравнить с эталонным ~10GB; объяснить любое увеличение первичными слоями, не объявлять успех при неподтверждённой эквивалентности.
- [x] Документировать настройки, путь рецепта/контекста, импорт, кеш, ограничения, ссылки на тесты/логи и SHA в docs; обновить GUI описание.
- [x] Итоговое независимое ревью Sol high, проверить каждое замечание, исправить и повторить затронутые проверки.
- [x] Commit `docs(gui): document builtin CI image build and acceptance`.

## Review tracking

### Соответствие реализации плану

Task 3 реализован коммитами `6120b06`–`6d28d65`, `f957cdf`, с исправлениями
`146d525` и `5899462`. RED/GREEN этапы сохранены в локальном журнале выполнения.
Контракт рецепта и FreezeFilesAsync проверяет `DockerComponentTests`;
выбранный context, отмену, версии/layout до seed, promotion и внешнюю смену
target — `ComponentBuildOperationTests`; удержание lease и crash —
`DockerComponentLifecycleTests`; перезапуск и ручное восстановление —
`DockerComponentRecoveryTests` и `ComponentBuildRecoveryTests`.
Контроль изменившихся документов также покрывает `DockerRecipeTests`.

Внутренние интерфейсы уточнены при реализации: `PrepareContextAsync` принимает
уже подготовленный seed, а `ComponentBuildOperation` владеет всей последовательностью
и блокировкой. Это позволяет проверить компоненты до долгой выгрузки базы.
Для всех компонентных ссылок используются уникальные aliases на проверенные
image ID, включая ссылки с digest: локальный digest сначала разрешается в ID,
alias проверяется до и после build, build выполняется без `--pull`. Такой способ
сохраняет фиксацию содержимого и исключает неявное обращение к registry на этапе FROM.
Имена отдельных тестов объединены в параметризованные сценарии без сокращения
проверяемого поведения. Повторная сборка с прежним ID из кеша проверена отдельно.

- [x] Sol high: план раунд 1, два независимых ревьюера. Приняты замечания: Designer process cancel, candidate/promote вместо прямой смены tag, pin компонентных ID, legacy env parser/база путей/tag mapping, seed limit16GiB, точная семантика no-cache, пустые defaults, folder picker, cleanup/recovery, runtime CI обеих seed modes. Дубликаты объединены, отклонённых замечаний нет.
- [x] Sol high: план раунд 2, два независимых ревьюера. Приняты: исправить имя import parser в интерфейсе, registry/recovery Designer, private ACL context, lease target/candidate до promotion, rollback/recovery при tag-success/inspect-failure, временные aliases cleanup, допустимый cache-same-ID. Уточнение B: преждевременное удаление при recovery не доказано, принимается как требование restart теста, не как существующий дефект. Отклонённых замечаний нет.
- [x] Claude opus-5 medium: план раунд 1/1. Приняты все 4: build args whitelist (refs в валидированный Dockerfile), точная схема отдельных component versions, запрет обхода активной CI блокировки, pre-promotion сравнение target. Отклонённых нет.
- [x] Self-review: требования покрыты задачами; согласованы поля, Snapshot, parser и lifecycle. Реализация разрешена прямым указанием пользователя после ревью; дополнительный approval handoff не нужен.
- [x] Sol: результат реализации, независимое ревью и необходимые исправления. Два независимых заключения на 3732cb9: новых блокирующих замечаний нет; прежние замечания исправлены и проверены.
