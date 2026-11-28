# Offline SSH server image build Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking. Independent reviews use GPT-6.1 Sol High as requested by the user.

**Goal:** Добавить опциональную сборку для подключения с признаком «Сервер без интернета»: подготовка в выбранном каталоге ПК и передача по SSH только изменившихся компонентов.

**Architecture:** Признак и «Каталог файлов для образа» сохраняются в профиле SSH; при снятом признаке каталог не актуализируется и работает обычная серверная подготовка. В автономном режиме GUI без локального Docker скачивает отдельные компоненты в каталоги 01–05, сравнивает содержимое с сервером и передаёт только различия. Инфраструктура подготовки публикует совместимые базовый образ, пакеты, scrot и шрифты; сервер готовит из них системный образ без сети и переиспользует его. Старые локальные файлы компонента удаляются только после успешной замены.

**Tech Stack:** .NET 10/WPF, HttpClient, System.Formats.Tar, SHA-256 внутри приложения, SSH.NET, Bash, Docker/BuildKit, GitHub release artifacts.

**Spec:** `docs/superpowers/specs/2026-11-27-offline-server-image-build.md`.

## Global Constraints

- Сервер может не иметь выхода в интернет. Docker на текущем ПК не обязателен.
- «Сервер без интернета» — дополнительная галка в настройках подключения, по умолчанию false. «Каталог файлов для образа» активно и обязательно только при включённой галке.
- Сохранять признак и каталог для каждого подключения; снятие галки не очищает файлы и не сбрасывает сохранённый путь. Старые профили остаются в обычном режиме.
- В обычном режиме выбранный автономный каталог не читать/актуализировать. Готовый runner скачивается на ПК в обоих режимах; для обычного режима используется внутренний кэш приложения.
- Структура каталога только для автоматически скачиваемого: `01_AstraLinux`, `02_SystemPackages`, `03_Scrot`, `04_Fonts`, `05_v8-runner` в порядке подготовки системных зависимостей. Платформа 1С, EDT, база и v8-ci берутся по существующим настройкам/источникам без копий в этом каталоге.
- После успешной проверенной замены хранить только актуальные управляемые файлы компонента; старую версию удалить. При ошибке сохранить старую. Занятые сборкой файлы удалить после освобождения; чужие файлы не удалять. Правило не меняет серверный retention.
- Проверка источников только с ПК; неизменный целый локальный файл не скачивать, неизменный целый серверный файл не передавать повторно. Имя/размер/ветка не заменяют идентичность содержимого.
- Сборка использует Linux x64; версии платформы/EDT не закрепляются в коде приложения.
- База/платформа/EDT находятся под `/srv/v8-ci/inputs/`; текущие сохранённые пути и владение совместимы с существующими профилями.
- «Оставить текущий» переиспользует фактический сохранённый файл; изменение/повторный выбор заменяет его атомарно после проверки.
- `develop` означает выбранный текущий коммит; запрещена тихая подмена последним релизом.
- Registry назначения необязателен: `local` не требует push/login.
- Никаких дополнительных полей SHA-256 и служебных ID в GUI; проверки выполняются автоматически.
- Не останавливать занятый GUI, пользовательские контейнеры или Docker daemon.
- Изменения проекта `sppr_gitflic` запрещены; тесты используют v8_ci_gitlab/изолированные fixtures.
- Финальная стандартная сборка `./build-release.ps1` только после освобождения EXE. Не пушить main.

## Review Focus

1. Чистый сервер без Docker cache: отсутствие любого FROM-образа не вызывает скрытый pull — Task 3/5.
2. develop опережает релизы: передаётся бинарник точного коммита либо понятная ошибка до сборки — Task 2.
3. Неполная/повреждённая загрузка, одинаковый размер изменённой базы и параллельные операции: локальный/серверный manifest не заменяет проверку содержимого, обновления атомарны — Task 1/2/3.
4. Registry недоступен: локальная сборка успешна, отдельная ошибка публикации не уничтожает готовый образ — Task 3/4.
5. Переключение режима/каталога и разрыв SSH: операция использует сохранённый snapshot настроек, прогресс восстанавливается без мерцания и ложной повторной передачи — Task 0.1/4.

## Состояние на момент составления

- Подтверждён полный список сетевых зависимостей в spec.
- Незавершённый черновик загрузки runner на ПК сохранён отдельно в `build/test-results/offline-image-plan-20261127/runner-preliminary.patch` и соседних RunnerReleaseDownload*.cs. Он не включён в срочный релиз; перед применением устранить найденный reviewer дефект потери commit при reuse (Task 2).
- На dockerman операция `138515d23d674fee9831f7eb23a752b1` построила основной образ, затем упала на CRLF в блоке серверной политики; это отдельная срочная регрессия Task 0.
- Существование опубликованного раздельного системного набора не подтверждено. Не создавать рабочую ссылку на ещё не существующий ресурс.
- Дополнение пользователя: автономный поток включается только галкой «Сервер без интернета»; каталог выбирается в настройках подключения и содержит только Astra, пакеты, scrot, шрифты и runner. Для остальных компонентов настройки уже есть. Повторные скачивания/upload исключаются; после успешной загрузки нового прежние управляемые файлы компонента удаляются.

## File structure and interfaces

- `gui/V8Ci.Gui/Servers/ServerSsh.cs`: нормализация команд Linux.
- `gui/V8Ci.Gui/Servers/ServerProfile.cs`, `Views/ServersView.xaml.cs`: поля и форма настройки подключения.
- `gui/V8Ci.Gui/Servers/RunnerReleaseDownload.cs`: получение Linux musl бинарника и точного commit на ПК; начатый код завершить в Task 2.
- Create `gui/V8Ci.Gui/Servers/OfflineImageBundle.cs`: manifest набора, каталоги `01_AstraLinux`–`04_Fonts` и проверка всех файлов в выбранном каталоге подготовки.
- Create `gui/V8Ci.Gui/Servers/ServerImageBuild.Offline.cs`: передача/импорт и проверка системного образа.
- `gui/V8Ci.Gui/Servers/ServerImageBuild.cs`, `.Inputs.cs`, `.Storage.cs`: интеграция с существующим staging, путями, блокировками и атомарной promotion.
- Create `tools/offline-image/Dockerfile`, `build.ps1`, `README.md`: подготовка раздельных переносимых компонентов Astra/packages/scrot/fonts и общего manifest в инфраструктуре выпуска.
- Create `.github/workflows/offline-image.yml`: проверка и выпуск набора зависимостей при изменении рецепта; публикация только после решения вопроса лицензий/источника артефактов.
- Create `gui/V8Ci.Gui/Assets/Docker/remote-offline.Dockerfile.template`; modify `remote-image-build.template`, `RecipeBuilder.cs`: автономный финальный рецепт только для раздела «Серверы».
- `Views/ServersView.ImageBuild.cs`, `RemoteImageBuildProgressView.cs`: этапы, пути на ПК/сервере, ошибки и восстановление.
- Test files: `OfflineServerSettingsTests.cs`, `OfflineImageBundleTests.cs`, `RunnerReleaseDownloadTests.cs`, `RemoteImageBuildTests.cs`, `ServerShellTextTests.cs`, `RemoteImageBuildProgressTests.cs`.

Public-to-assembly contracts to define before dependent tasks:

```csharp
internal sealed record OfflineComponentFile(string Component, string LocalPath, string RelativePath, string Sha256, long Bytes);
// OfflineImageBundle owns disposable component leases. SourceManifestDigest is the
// source registry manifest identity; imported Docker ImageId is observed separately.
// BaseLayers contains verified config rootfs diffIDs, checked after docker load.
internal sealed class OfflineImageBundle : IDisposable;
internal sealed record RunnerDownload(byte[] Binary, string Commit);
// Add to ServerProfile, missing JSON fields retain these defaults:
public bool ServerWithoutInternet { get; init; } = false;
public string ImageFilesDirectory { get; init; } = "";
// All large dependency archives remain on disk, not in byte[].
Task<OfflineImageBundle> OfflineImageBundleCache.PrepareAsync(string imageFilesDirectory, CancellationToken ct, IProgress<string>? progress);
Task<RunnerDownload> RunnerReleaseDownload.DownloadAsync(RemoteImageInputs inputs, CancellationToken ct);
Task ServerImageBuild.ImportOfflineBaseAsync(OfflineImageBundle bundle, string operation, CancellationToken ct, IProgress<RemoteImageTransferProgress>? progress);
```

Режим/каталог также добавить в сериализуемые данные конкретной операции (RemoteImageInputs),
копируя из ServerProfile один раз при старте. При восстановлении использовать snapshot
операции, а не новые значения профиля. Для старых операций отсутствующий признак false.

### Task 0: Исправить текущую регрессию Bash и чтения статуса

**Files:** ServerSsh.cs, ServerImageBuild.cs, ServerShellTextTests.cs, RemoteImageBuildTests.cs.

- [x] Добавить red-тест: сгенерированный build.sh со включённым policy overlay содержит только LF и проходит настоящий `bash -n`; воспроизвести CRLF в командах GetStatusAsync.
- [x] Выполнить тест: обе проверки policy overlay упали до нормализации. На сервере подтверждён syntax error возле `fi`, строка 94.
- [x] Нормализовать отправляемые Linux-команды и текстовые shell-файлы в общем месте, shell-stdin финализации — в его callsite; не изменять бинарные потоки и stdin с паролями.
- [x] Повторить тесты: 177 целевых проверок прошли. Пробник с настоящим ServerSsh/GetStatusAsync прочитал `failed / image` и 65520 символов журнала текущей операции. Пользовательская операция не перезапускалась.
- [x] Commit `335ec4f` — `fix: normalize Linux scripts and SSH commands`. Стандартный срочный релиз 0.1.24 собран после закрытия GUI: Windows CLI/GUI, Linux GNU/musl и ZIP; SHA sidecars совпали, 4 packaging tests прошли. Повторное ревью GPT-6.1 Sol High проверило реальный git show и не нашло блокеров.

### Task 0.1: Дополнительный режим в настройках SSH-подключения

**Files:** ServerProfile.cs, Views/ServersView.xaml.cs, OfflineServerSettingsTests.cs.

**Produces:** ServerProfile.ServerWithoutInternet, ImageFilesDirectory и snapshot режима в RemoteImageInputs.

- [ ] Red-тесты: старый JSON без новых полей → false; новая галка снята; поле каталога отключено; включение активирует поле; повторное открытие сохраняет каталог; два сервера хранят разные настройки.
- [ ] Запустить `dotnet test gui/V8Ci.Gui.Tests --filter FullyQualifiedName~OfflineServerSettingsTests` и подтвердить FAIL.
- [ ] Добавить галку «Сервер без интернета» и поле «Каталог файлов для образа» с выбором папки и копированием пути в форме SSH. При снятии галки сохранить путь, отключить поле; не создавать/проверять/актуализировать каталог в обычном режиме.
- [ ] При подготовке offline проверить непустой доступный для записи путь. Выбор новой папки не удаляет старую; повторно использовать только найденные и проверенные файлы новой папки.
- [ ] Фиксировать режим и путь при старте операции. Тест: переключение профиля на обычный режим/другую папку не меняет данные уже начатой операции.
- [ ] Проверить профиль/форму и commit `feat: configure optional offline server preparation`.

### Task 1: Раздельный системный набор и каталог актуальных файлов без Docker на ПК

**Промежуточная проверка 2026-11-28:** реализованы desktop HTTP/cache, manifest/config/layers Astra,
253 deb-пакета с локальным индексом, scrot с исходниками/лицензией, 11 установщиков шрифтов.
15 целевых тестов прошли. Настоящая подготовка GUI собрала 267 файлов; второй проход
не скачал содержимое повторно (`build/offline-image/gui-live-test-v5.log`). Docker-load
проверен по rootfs/архитектуре: импорт может изменить manifest/ImageId, поэтому digest
registry не сравнивается напрямую с imported ImageId. Системный рецепт успешно собран
с `--network=none --pull=false --no-cache` (`system-build-test-v5.log`), включая scrot/font assertions.
Причина первоначального сбоя apt найдена: обработчик docker-clean очищал заранее
скопированные .deb при локальном apt update; копирование перенесено после update.
Общий GUI-прогон, подключение набора к SSH и конечная изолированная приёмка ещё не завершены.

**Files:** tools/offline-image/*, .github/workflows/offline-image.yml, OfflineImageBundle.cs, OfflineImageBundleTests.cs.

**Consumes:** включённый ServerWithoutInternet, ImageFilesDirectory, зафиксированные base digest и packages из RecipeBuilder/Dockerfile.template.
**Produces:** `OfflineImageBundleCache.PrepareAsync` и manifest каждого реального файла: component, immutable URL, size/hash; отдельно base ImageId/reference, архитектура, ревизия рецепта и notices. Каталоги 01–04 содержат соответствующие файлы, а не пустые папки вокруг единого образа.

- [ ] Добавить fixture-тесты: загрузка без docker.exe; `01_AstraLinux/<recipe>/`; HTTP 304/неизменный digest → 0 скачанных байт; изменённый manifest → только новый артефакт; обрыв/повтор; повреждённый файл; неверная архитектура; параллельный доступ; большой архив не читается целиком в RAM.
- [ ] Запустить `dotnet test gui/V8Ci.Gui.Tests --filter FullyQualifiedName~OfflineImageBundleTests`; ожидаемый FAIL до реализации.
- [ ] В инфраструктуре подготовки сформировать Docker-load-compatible архив закреплённой Astra; полный набор runtime deb-пакетов и транзитивных зависимостей для неё; готовый scrot, собранный на этой Astra; дистрибутивы шрифтов. Локаль/fontconfig входят в пакетный набор. Компилятор/scrot-builder остаются в инфраструктуре подготовки; 1С, EDT, база и секреты не включаются.
- [ ] Проверить условия распространения Astra/fonts и наличие всех notices. При препятствии зафиксировать точную альтернативу доставки до изменения GUI. Не считать этап завершённым без реально доступного архива.
- [ ] Реализовать потоковое HTTP скачивание по компонентам в `01_AstraLinux`, `02_SystemPackages`, `03_Scrot`, `04_Fonts`, условные ETag/Last-Modified запросы или сверку опубликованного digest, временный файл + проверка + атомарное переименование, разрешённые HTTPS источники, межпроцессную блокировку. Не доверять только размеру/имени; при снятой галке этот код не вызывается.
- [ ] Платформу/EDT/базу/v8-ci читать по имеющимся настройкам/источникам, не копировать в каталог подготовки. Добавить тест отсутствия лишних каталогов и копий. База с тем же именем/размером, но другими байтами обязана обновиться на сервере.
- [ ] После успешной проверки/фиксации нового manifest удалить старые управляемые файлы соответствующего компонента и пустые старые version-каталоги; чужие и неизменившиеся компоненты не трогать. Закреплённые активной сборкой файлы удалить после освобождения. Повторный запуск завершает прерванную очистку. Проверять фактические пути внутри выбранного каталога, не следовать symlink/junction наружу.
- [ ] Тесты очистки: новый файл заменяет старый; ошибка HTTP/проверки оставляет старый; новый manifest зафиксирован, процесс упал до очистки → следующий прогон дочищает; параллельная сборка не теряет свой файл; пользовательский файл/ссылка наружу не удаляются.
- [ ] Повторить fixture-тесты и фактическое скачивание опубликованного артефакта; проверить отсутствие вызовов локального Docker.
- [ ] Commit `feat: prepare portable offline CI system base`.

### Task 2: Linux v8-runner скачивается на текущий ПК

**Files:** RunnerReleaseDownload.cs, RunnerReleaseDownloadTests.cs, ServerImageBuild.cs, remote-image-build.template; отдельно необходимый канал веточных артефактов в репозитории v8-runner.

**Consumes:** репозиторий, версия/ветка из RemoteImageInputs.
**Produces:** `RunnerReleaseDownload.DownloadAsync` и переданный context/inputs/v8-runner.

- [ ] Red-тесты HTTP-fixtures: версия с/без `v`, URL с/без `.git`, develop совпадает с release commit; develop новее релиза не получает старый бинарник; нет нужного asset; повреждённый/слишком большой архив; Windows/ARM вместо ELF x64; отмена.
- [ ] Запустить выбранные тесты и подтвердить FAIL.
- [ ] Завершить начатый downloader; в offline режиме сохранять бинарник и provenance в `<ImageFilesDirectory>/05_v8-runner/<version-or-branch>/<commit>/`, в обычном — во внутреннем кэше приложения. Условные проверки/неизменный commit не скачивают бинарник повторно. После успешной замены удалить старый неиспользуемый runner по правилам Task 1. Внутренняя проверка manifest/размеров/hash не добавляет полей пользователю.
- [ ] Обеспечить готовые Linux musl артефакты для текущего develop с commit metadata. Если текущая ветка не имеет артефакта, обеспечить канал подготовки в CI runner: публично скачиваемый asset с immutable commit в имени/manifest. Не использовать требующий GitHub PAT Actions API как скрытую обязательную зависимость GUI; не переносить сборку обратно на SSH-сервер и не требовать Docker/Rust на ПК пользователя.
- [ ] Сохранять commit/provenance вместе с runner, переносить их при reuse и безопасно мигрировать старые профили без этих данных. «Оставить текущий» не выполняет HTTP-запросы; смена репозитория/revision сбрасывает reuse. Добавить тест полного пути reuse → succeeded → Verified → финализация.
- [ ] Передать binary по существующему SSH upload с прогрессом; удалить серверные rustup/Cargo/git-fetch и использование remote-runner.Dockerfile из нового потока. Сохранить восстановление уже запущенных старых операций.
- [ ] Прогнать fixture/SSH tests и фактическую загрузку Linux runner на ПК, зафиксировать версию и commit.
- [ ] Commit `feat: download remote build runner on the desktop`.

### Task 3: Импорт и сборка на сервере без сети

**Files:** ServerImageBuild.Offline.cs, ServerImageBuild.cs/.Storage.cs, RecipeBuilder.cs, remote-offline.Dockerfile.template, remote-image-build.template, RemoteImageBuildTests.cs.

**Consumes:** snapshot режима/каталога операции, OfflineImageBundle, RunnerDownload и уже существующие локальные база/платформа/EDT. OfflineImageBundle нужен только при включённом признаке.
**Produces:** проверенный CI candidate и прежняя atomic promotion входов.

- [ ] Red-тесты: чистый daemon; reference занят другим digest; прерванный импорт; нехватка диска; второй процесс; registry недоступен. Повторный запуск с тем же содержимым → 0 SSH upload неизменившихся входных артефактов; один удалённый/изменённый файл → upload только его; изменённая база того же имени/размера → передача базы.
- [ ] Запустить фильтр `FullyQualifiedName~RemoteImageBuild` и подтвердить ожидаемые FAIL.
- [ ] Проверять серверный manifest и фактические digest/принадлежность отдельных файлов перед upload; совпадающие файлы переиспользовать, сетевой upload пропускать. Базовый образ уже импортирован → не передавать его архив и не выполнять load. Подготовленный системный образ соответствует manifest/архитектуре/ревизии рецепта → не передавать его зависимости и не готовить повторно, даже если временные архивы на сервере очищены.
- [ ] Применить это правило также к встроенному v8-ci, служебным рецептам и scripts: хранить проверяемые общие копии в принадлежащем приложению серверном кэше и переиспользовать при staging, а не передавать их заново в каждую операцию. Изменение содержимого v8-ci при той же версии обязано обновить копию; тест второго прогона считает все неизменившиеся входные артефакты, включая небольшие runtime/scripts. Новые метаданные конкретной операции (ID, build.sh) могут передаваться, но не учитываются как повторная передача дистрибутивов.
- [ ] Передать только отсутствующие/отличающиеся компоненты, сверить hash; импортировать Astra и проверить ImageId/архитектуру. Нельзя считать образ подходящим только по tag или локальной записи об удачной передаче.
- [ ] Подготовить системный образ отдельным recipe из локальной Astra, переданных deb-пакетов, готового scrot и шрифтов. Установка пакетов строго из локальных файлов (`--no-download`), без apt update к внешним источникам и сетевых post-install действий; полный набор зависимостей доказать тестом на чистой Astra. Шрифты устанавливаются из переданных дистрибутивов без SourceForge. Полученный образ помечать ревизией manifest и проверять его фактический ImageId.
- [ ] Финальный remote offline recipe `FROM` проверенного локального системного образа не содержит сетевых скачиваний, Debian-font stage или компиляции scrot. COPY существующих локальных входов; install.sh запускает локальные 1С/EDT installer.
- [ ] Использовать локальный builder с загруженным образом, `--pull=false --network=none`; исключить внешний Dockerfile syntax frontend и другие неявные pull. Policy overlay также `--network=none --pull=false`.
- [ ] При снятой галке сохранить обычный сетевой способ подготовки системных зависимостей; не проверять и не заполнять каталог пользователя и не требовать системный offline bundle. Тесты обоих режимов обязательны, включая старые операции без полей режима.
- [ ] Включить размеры всех архивов/пакетов, их распаковки, новых слоёв и входов в проверку диска до передачи.
- [ ] Сохранить проверки базы, runner, platform/EDT, блокировки и rollback. Push выполняется только после успешной автономной сборки; его ошибка не теряет candidate.
- [ ] Прогнать unit и настоящий Docker build на изолированном daemon со сброшенным cache; сохранить доказательства отсутствия сети.
- [ ] Commit `feat: build server CI images without external downloads`.

### Task 4: Понятные этапы и восстановление GUI

**Files:** ServersView.ImageBuild.cs, RemoteImageBuildProgressView.cs, соответствующие view tests.

**Consumes:** события подготовки/передачи, status/log существующей операции.
**Produces:** в offline режиме «Проверка файлов на ПК», «Актуализация файлов на ПК», «Проверка файлов на сервере», «Передача изменённых файлов», «Подготовка системного образа», «Сборка без интернета», «Проверка», опционально «Публикация».

- [ ] Red-тесты: повторная сборка из кэша и с готовыми серверными файлами; обычный режим без offline этапов; ошибка HTTP до SSH; разрыв SSH; закрытие/открытие GUI; большая CLI-консоль; обновление без мерцания/прыжков прокрутки.
- [ ] Реализовать этапы и покомпонентные статусы «Готов, без изменений», «Загружается», «Подготавливается», «Уже на сервере», «Передаётся». Проценты и объём передачи считать только по реально нужным файлам; проверку/сборку показывать без вымышленных процентов. Пропущенные этапы завершать явно.
- [ ] Показать выбранный каталог подготовки и локальные/серверные пути с копированием. Нумерованные каталоги ПК не менять на серверные пути; обычный режим не показывает неиспользуемый каталог.
- [ ] При сбое чтения статуса сохранять последний подтверждённый этап, показывать причину и повторное чтение; не создавать ложное впечатление «зависло на передаче».
- [ ] «local» не показывает обязательную публикацию; registry не превращается в требование сборки.
- [ ] Прогнать view tests при 1024/1380/2500 px и существующие проверки стабильной прокрутки. Computer Use не запускать.
- [ ] Commit `fix: show offline preparation and recover remote build progress`.

### Task 5: Приёмка, независимое ревью и релиз

**Files:** tests/shell/*, docs/superpowers/reviews/2026-11-27-offline-server-image-build.md; стандартный build/release.

- [ ] На 192.168.1.43 создать изолированный test daemon/namespace без внешней сети, сохранив SSH и действующие сервисы; не менять глобальный firewall и не останавливать Docker.
- [ ] Прогнать четыре состава: dt + EDT, dt без EDT, 1CD + EDT, 1CD без EDT. Отдельно: новая версия платформы; замена той же базы; свежий develop; GUI restart; повреждённый bundle; повторный запуск из кэша.
- [ ] Проверить галку/путь на двух профилях; при снятой галке каталог не меняется. Включённый режим создаёт только структуру 01–05 для сетевых зависимостей; копий платформы/EDT/базы/v8-ci нет. При неизменных источниках и серверных файлах второй прогон: только проверки, скачано 0 байт и передано 0 байт входных артефактов. Изменить один компонент — обновляется/передаётся только он, старая локальная версия удаляется после успешной замены.
- [ ] Подтвердить, что на первом прогоне не было ни cached FROM, ни cached RUN layers; capture/правила сети доказывают отсутствие внешнего трафика, а не только текст Dockerfile.
- [ ] Независимое ревью GPT-6.1 Sol High: офлайн-граница, точность develop, целостность/секреты, восстановление и UX; исправить замечания и повторить затронутые проверки.
- [ ] Когда пользовательский GUI освобождён: `./build-release.ps1`; проверить Windows CLI/GUI, Linux GNU/musl, SHA sidecars и ZIP версии Cargo.toml. До этого не заменять EXE.
- [ ] В отчёте отдельно указать: проверенные offline сценарии, публикацию в registry и автономную установку Docker (последняя вне этого плана).
- [ ] Commit `test: verify offline SSH image builds and release artifacts`; публикацию/пуш выполнять по действующим разрешениям пользователя, не пушить main.
