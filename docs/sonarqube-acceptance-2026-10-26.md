# SonarQube: фактическая приёмка 2026-10-26

Итог: развёртывание, Docker-пробы, выпуск 0.1.19 и реальный GitLab Sonar job
проверены. Runner сохранён с лимитом 1 по явному решению пользователя;
одновременное выполнение анализов и MR/new-code context не проверены.

## Развёртывание — проверено

Цель: dockerman, 192.168.1.59, `/srv/sonarqube`.
Пользователь явно подтвердил установку SonarQube/PostgreSQL/BSL,
смену admin-пароля и HTTP в доверенной LAN.

- Docker 29.8.1, Compose 5.5.1; до установки порт 9000 свободен,
  deployment и его Compose-тома отсутствовали.
- Образы закреплены digest в `examples/sonarqube/compose.yaml`.
- `sonarqube-db-1` и `sonarqube-sonarqube-1`: healthy.
- LAN `http://192.168.1.59:9000/api/system/status`:
  `version=26.2.0.119303`, `status=UP`.
- API installed plugins: `communitybsl=1.20.0`,
  `communityBranchPlugin=26.2.0`.
- Дополнительно по запросу пользователя установлен `l10nru=25.7`:
  официальный sonar-l10n-ru-plugin-25.7.jar, SHA256
  `cd79449d20010968f7bac3002672378b70a03a7ae6fb3fb3f2935db1af195617`.
  JAR находится в persistent extensions volume. После перезапуска только
  SonarQube обе службы healthy, API UP; PostgreSQL и runner не перезапускались.
  API локализации отдаёт 4873 русских строки, браузер показывает русский
  экран входа. Часть новых текстов интерфейса остаётся английской.
  Инвентаризация прежних JAR и копия нового пакета сохранены на сервере в
  `/srv/sonarqube/backups/russian-pack-25.7-20261026`.
- BSL JAR проверен SHA256 до установки; bundled branch plugin сохранён.
- Свежие логи: Web Server operational, Compute Engine started,
  SonarQube operational.
- Начальный admin-пароль сменён; authenticated validate: `valid=true`.
  Пароль не печатался. Файлы `.env`, `.admin-password`, `.admin-curl.cfg`
  принадлежат root с правами 0600 в `/srv/sonarqube`.
- PostgreSQL не публикует порт на хосте; Sonar слушает LAN IP:9000.
- Соседние registry, runner и Allure продолжают работать.

Первый запрос смены пароля отклонён HTTP 400: генератор hex не выполнял
требования API к uppercase/lowercase/digit/special. После чтения описания
живого API генерация исправлена; `finish-dockerman-admin.sh` завершил
согласованную смену пароля. Лишний CR в конце PowerShell stdin дал exit127
после успешных действий; добавлен явный exit для будущих запусков.
Последующая отдельная проверка завершилась exit0 и подтвердила состояние.
Повторная установка и удаление томов не выполнялись.

## Linux-анализ и жизненный цикл — проверено

После отдельного явного подтверждения пакета Linux-проб создан приватный
проект `v8_ci_gitlab` (основная ветка `develop`) и project analysis token
со сроком до 2027-01-24. Значение токена не выводилось; файл находится
в закрытом каталоге `/srv/v8-ci-gitlab/work/sonar-acceptance-20261026`.
Закреплённый scanner image скачан с проверенным digest.

Первая проба остановилась до обращения к Docker: сокращённая конфигурация
`ci-linux --only-stage sonar.scan` сохраняла default `ci-local`, которого
уже не было в сокращённом наборе pipeline. Регрессионный тест воспроизвёл
`UnknownDefaultPipeline`, затем прошёл после исправления (`0ef83ae`),
вместе с остальными 70 проверками конфигурации. Успешный анализ этим
запуском не подтверждён. Перед повторением требуется новый релиз.

Повторный запуск `dd040042-4e86-4db9-b482-2fa07c7bb192` прошёл загрузку
конфигурации и остановился на проверке файлов до scanner. В закреплённом
образе отсутствуют `find` и `cmp`; фактический `sonar_scan.log` содержит
`command not found`. Auto повторил проверку через copy и тоже отказал.
`sonar-resources.json` подтверждает `cleanup=clean`. В `835baac` проверка
заменена на встроенный Python из того же scanner-образа: точный список
обычных файлов, запрет ссылок/специальных файлов, ошибки обхода и SHA-256.
Регрессионная проверка RED → GREEN, scanner suite 18/18; реальный повтор
остаётся необходимым после новой сборки.

После исправлений полный пакет из семи сценариев завершился exit0:

| Сценарий | CLI exit | Результат |
| --- | --- | --- |
| Linux mount | 0 | submitted, исходники не копировались, run store скрыт |
| Forced copy | 0 | submitted |
| Auto при `.env` | 0 | submitted через copy |
| Forced mount при `.env` | 3 | отказ до scanner |
| Timeout | 3 | failed, очистка подтверждена |
| Cancel | 130 | failed, очистка подтверждена |
| Повтор после отмены | 0 | submitted |

Все сценарии проверяют отсутствие owned контейнеров/временных томов по
nonce и `cleanup=clean`. Успешные анализы наблюдали фактическую JVM;
значение токена отсутствовало в её argv, Docker argv и журнале.
Наблюдатель использует тот же frozen context/config, что и v8-ci.

Основной mount run: `88c24c0a-2e82-451f-8538-182ad0afe1d0`,
task `620102d2-78dd-45d8-b41f-dbf4a765fe57`, серверный статус SUCCESS.
Copy run: `8619f891-1386-45f0-bea6-4f9078b3e579`,
task `8c75d638-6627-4bbd-a1b3-05f2ff92e932`.
Последний повтор: `c420513f-8332-4365-90b8-5ecfd7e2b55d`,
task `d7da9742-6b57-44dc-b341-da1bd0733f48`.

[Результат develop](http://192.168.1.59:9000/dashboard?id=v8_ci_gitlab&branch=develop):
API показывает 130 файлов, ncloc=11582, 1755 замечаний; проверено правило
`bsl-language-server:ScheduledJobHandler` и SCM blame BSL-файла.
Исходный commit checkout: `c67d978e2abda1dd7b3ad6d4de8dc2e662b6c37d`.
BSL-код между пробами не менялся; manifest отличается при явной смене
transport в `v8ci.yaml`, поскольку YAML входит в набор входных файлов.

Чистая mount-проба временно убирает исключённый шаблон
`tools/ci/.env.example` из отдельного checkout и даёт scanner UID1000
доступ на обход родительского `build`. Оба изменения восстанавливаются
в `finally`; закрытые run directories остаются перекрыты пустым RO томом.
Исходная копия с шаблоном/закрытым родителем безопасно выбирала copy.

Эти пробы запускали CLI на Linux-хосте в каталоге с известным runner bind
mapping. Запуск самого CLI внутри runner-контейнера и Windows → dockerman
copy пока не выполнены. Desktop mount/copy проверены отдельно ниже.

## Windows Desktop: mount и copy

Пользователь отдельно подтвердил эти две пробы. Docker context:
`desktop-linux`, endpoint `npipe:////./pipe/dockerDesktopLinuxEngine`;
тот же pinned scanner digest. Отдельный checkout commit `c67d978`, develop.

| Проба | Run ID | CE task | Результат |
| --- | --- | --- | --- |
| mount | `02fb75e4-9c68-4555-9528-2ced0ff67f81` | `4ff2178a-ac13-4ccf-bbdd-9a8842f04846` | submitted, server SUCCESS |
| copy | `3dcaf152-6abb-4a2f-aed0-e6e6c8c50913` | `79f69d88-59ae-46c3-b404-32fd51cb3d5d` | submitted, server SUCCESS |

В обоих случаях cleanup=clean, owned контейнеры/тома отсутствуют, token
не найден в CLI-логе. Mount: source-volume и команды копирования исходников
отсутствуют, внутренний build/v8-ci перекрыт пустым RO томом. Copy: отдельный
source-volume присутствовал в ownership record и затем удалён. Manifest SHA:
mount `182daa60fc9714a65ebb22a24ecc8ff8e640f8690dedd5063c11a7c5547713b9`,
copy `e34aff8b74ee4608cb417e733aa16fa0eabc91061285611f9ea7d93737a8bcb3`.
Различаются из-за намеренно разного scanner.transport в тестовом YAML.
Read-only API после обеих отправок: 130 files, 11582 ncloc, 1755 violations;
у BSL-файла подтверждён SCM blame. Scanner записал revision c67d978.

Первый запуск `27190c9e-b4a7-43ec-8743-28d1c5fe07a0` выявил реальную
ошибку: Desktop сообщает отсутствующий том как `volume NAME not found`,
а код принимал только `no such`. До создания ресурсов проба остановилась,
сохранив uncertain record. Исправление `e9a3aa1`: точное имя ресурса и
проверка exit1/нет truncated stderr; регрессионный тест RED→GREEN,
20/20 Docker-тестов PASS, включая отказ для посторонних not-found ошибок.
Успешные Desktop-анализы выше выполнены Windows CLI из этого релиза:
SHA256 `85398edddf3f7d133f7c103fb9fc41b5eb0200426bf87c653c8532601b7fb516`.

Команда ручной очистки исходной записи выявила второй дефект:
open_local_workspace отвергал Sonar-only lifecycle=cleanup-pending.
Исправление `6108d50` разрешает открытие только cleanup-pending с pending
Sonar resources; running и managed guards сохранены. Тест RED→GREEN,
75 RunStore + 20 Docker PASS; полная Rust-регрессия 723 passed, 0 failed,
4 ignored; Clippy all-targets -Dwarnings PASS.

Полная команда очистки выявила следующий переход: после успешной очистки
resources запуск оставался cleanup-pending, а общий путь вызывал только
cleanup_retained_run. Исправление `6083678` проверено реальным CLI-тестом
`cleaned_sonar_resources_allow_cli_to_finish_pending_local_cleanup` RED→GREEN:
повторный вход разрешён с валидной clean Sonar record, команда завершает
abandoned run, сохраняя исходный terminal_exit. Running/managed guards
остаются. Фактическая запись `27190c9e…` очищена CLI из test build этого кода:
resource phase=finished, cleanup=clean, lifecycle=terminal, retained=false,
exit=infra. Код команды 3 отражает исходный результат анализа, не ошибку
очистки. Полная Rust-регрессия: 724 passed, 0 failed, 4 ignored;
Clippy all-targets -Dwarnings PASS. Итоговый релиз ниже включает этот код.

Приватные локальные evidence: windows-desktop-scanner-retry.log,
windows-desktop-api.log, windows-desktop/{mount,copy}.json в workspace плана.

GitLab pipeline ещё не запускался; push не выполнялся. Аннотации реального
job, failed retry и параллельные pipeline остаются критериями приёмки.
MR-анализ также не проверен реальным MR.

### Готовность установленного GitLab runner

Read-only discovery после Desktop-приёмки подтвердил: реальный CI использует
`/srv/v8-ci-gitlab/tools/v8-ci`, SHA256
`82feeb3fe0c5140ac340e73044d44fc2a1b10e7c043ae9f3bf3c78abc168b890`
(root:root,0755). Это другой бинарник, чем проверенный текущий релиз.
Policy `/srv/v8-ci-gitlab/tools/v8-ci-policy.yaml`, SHA256
`dc56d68aad8d3927bc09f9a6af4cec09f70972d8bb0101d1313ab6ef62346169`
(root:root,0644), имеет block list allowed_env без SONAR_TOKEN.

На момент этого discovery до реального pipeline требовались операции: обновить установленный CLI
на проверенный musl-релиз с backup/rollback, точечно добавить SONAR_TOKEN в
allowlist, задать masked GitLab variable и разрешить push/запуск. Существующий
deploy-v8-ci-dockerman.ps1 использует PuTTY; для исполнения по текущему docker
skill требовался OpenSSH-вариант. На момент discovery CLI/policy/variables не изменялись;
дальнейшее фактическое развёртывание описано ниже.
Evidence: gitlab-tools-discovery.log в workspace плана. Эта проверка
готовности не является доказательством работы annotations в GitLab.

## Windows → dockerman и CLI внутри runner

После подтверждения пользователя выполнены обе оставшиеся Docker-пробы
текущими release-бинарниками 0.1.19 (SHA256 приведены ниже).

- Windows → dockerman через временный SSH-туннель: Auto выбрал Copy.
  Run `faa16347-1f7d-4a74-90eb-8f74cb9d8884`, CE task
  `df1f638a-ad0c-4216-b263-efa3ba81632f` — SUCCESS.
- CLI внутри существующего runner `fea3102a…`: Auto выбрал Mount без
  source-volume. Run `1a114c18-b5f0-45d0-961e-99b6bc00b501`, CE task
  `a2f87cde-1ac2-437f-943e-21d40937fc51` — SUCCESS.

Оба результата submitted; ресурсы finished/clean, owned контейнеров и томов
не осталось, токена в логах нет. Временные SSH-туннель и Docker context удалены.
SonarQube UP, SonarQube/PostgreSQL healthy, runner running. Хеши установленного
CLI и policy совпадают с discovery выше: тест использовал отдельный CLI.

Windows-проверка сначала остановилась после успешного анализа: новый каталог
`.leases` был ошибочно принят за второй запуск. Отбор исправлен на UUID-каталоги,
воспроизведение и проверка отбора PASS. Уже отправленный анализ проверен без
повторной отправки: API SUCCESS, source-volume и cleanup сверены, логи проверены
на токен. Приложение не менялось, пересборка релиза не требовалась.

Приватные evidence в workspace плана: windows-dockerman/auto.json,
windows-dockerman/auto.log, runner-acceptance-execute.log, remote-final-api.log.
Настоящий GitLab pipeline, annotations, retry и параллельные pipeline
по-прежнему не проверены; эта проба runner выполнялась через docker exec.

## Развёртывание CLI и настоящая GitLab-приёмка

По запросу пользователя продолжить самостоятельно установлен CLI 0.1.19:
musl SHA256 `aa62803c0aae29da9ec81d74afe15b103b6278f6e814f3cab30b3d881aa51263`.
Установщик использовал OpenSSH, паузу/drain GitLab runner, activation lock,
резервирование трёх файлов и атомарную замену с rollback при ошибке.
Backup: `/srv/v8-ci-gitlab/tools/sonar-backup-0.1.19-20261026`.
В policy добавлены SONAR_TOKEN и разрешённый корень `/srv/v8-ci-gitlab/work`;
итоговый SHA256 policy `386435690c3ac17fc7668c127eccf3596378cddd5d0127938ca749a7f2ac2192`.
Первый настоящий staged scan выявил пустые allowed roots; до исправления
сканер не запускался. Исходная policy и промежуточная версия сохранены.

GitLab project 2: создана masked, unprotected, scope `*` переменная SONAR_TOKEN
с существующим project analysis token (значение не сохранялось в evidence).
Runner online, paused=false; контейнер не перезапускался.
В develop опубликованы локальные 4ab1473 и c67d978 с ci.skip. Основная
.gitlab-ci.yml теперь содержит Sonar annotations/dotenv и GIT_DEPTH=0.
Полный 1C/release/notify pipeline не запускался в рамках этой приёмки.

Отдельная GitLab-ветка `codex/sonar-acceptance-0.1.19`, commit
`91d1d4cedc9d08780e04e03ff6ca988266204230`: один sonar_acceptance job,
staged pipeline из sonar.scan, штатный --ci-context gitlab и handoff.
Первоначальная команда приёмки несовместимо сочетала --only-stage и
--ci-context; это исправлено в CI fixture, приложение не менялось.

| Проба | Pipeline | Job | Результат | Annotations |
|---|---|---|---|---|
| Успешный анализ | [34](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/34) | [162](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/jobs/162) | success, CE SUCCESS | есть |
| Неверный токен после успеха | [35](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/35) | [163](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/jobs/163) | failed | нет, artifact HTTP404 |
| Retry неудачного job | 35 | [164](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/jobs/164) | failed | нет, artifact HTTP404 |
| Первый из двух одновременно созданных pipeline | [36](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/36) | [165](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/jobs/165) | success, CE SUCCESS | есть |
| Второй | [37](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/37) | [166](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/jobs/166) | success, CE SUCCESS | есть |

В настоящем UI job162 подтверждён External links → SonarQube; screenshot
`gitlab-acceptance/job-162-link.png` в приватном workspace плана.
Sonar API подтвердил revision всех трёх анализов равным SHA GitLab commit.
Для всех пяти запусков cleanup=clean, owned контейнеров/томов нет,
токена в логах нет. SonarQube UP, обе службы healthy.

Ограничение: jobs165/166 фактически выполнялись последовательно
(12:57:04.872–12:57:40.817Z и 12:57:40.925–12:58:16.554Z).
У runner concurrent=1 и limit=1. Пользователь явно выбрал сохранить лимит 1
и отметить одновременное выполнение непроверенным. Конфигурация runner
не изменялась; этот критерий исключён пользователем из текущей приёмки.
MR/new-code context остаётся непроверенным: MR не создавался.

Приватные evidence: gitlab-acceptance/summary.json, job-times.json,
verified-*.json, annotations-*.json, installation.json, server-verification.log.
В рамках этого этапа изменялись operator assets/docs, приложение и локальный
релиз не менялись; повторная сборка не требовалась.

Решения при исполнении: для приёмки использована отдельная ветка с одним
Sonar job, чтобы не запускать release/notify; policy расширена только на
рабочий каталог runner; существующий project analysis token передан в masked
GitLab variable. Runtime отправляет отчёт и ссылку без ожидания Quality Gate.
MR/new-code context и полный 1C pipeline не входили в выполненные пробы.

## Регрессия и локальный релиз 0.1.19

После последних изменений приложения (`6083678`): cargo test — 724 passed,
0 failed, 4 existing infrastructure tests ignored; Clippy all-targets
с `-D warnings` — PASS. Доступная GUI-регрессия — 754/754 PASS; ещё
32 Workstation-сценария требуют отдельных настроек стенда. Первый полный
GUI-запуск имел 34 ошибки: отсутствующие prerequisites и 4 fixture timeout;
таймауты не повторились в доступном полном прогоне.

Стандартный `build-release.ps1` завершился exit0. Четыре бинарника,
их SHA256 sidecars и содержимое ZIP сверены; CLI сообщает 0.1.19.
Актуальные native GUI/companion smoke tests — 2/2 PASS.

- Windows CLI SHA256: `a909b4226765b9e92cfacd88e501e6aaf3ac4da662e50087c084dff5da0a975d`.
- Windows GUI: `e512ba413daa05fc7cfab93a257b74c1adb03b812942c097e55b008ebe98b651`.
- Linux GNU: `e1d491560aeb8a201eb927601159a11e4daee67456a619e28ea18e753d1b77d5`.
- Linux musl: `aa62803c0aae29da9ec81d74afe15b103b6278f6e814f3cab30b3d881aa51263`.
- `build/release/v8_ci_v0_1_19.zip`: `990ce1c239501cff4bcd061399e4c25de8d330c74aba1b82caac2222e0d77689`.

## Исправление локального запуска Sonar после проверки через GUI

Запуск `50e7640a-a946-48a3-a711-128afe9a92b0` подтвердил два дефекта:
Sonar ожидал завершения проверок 1С вопреки отсутствию `needs`, а политика
GUI не запрашивала корень исходников (`project root is outside allowed policy roots`).
Подготовка и Sonar переведены в существующую очередь graph workers с короткими
транзакциями RunStoreAccess. Сохраняются max_parallel, явные needs, отмена,
передача подготовленной базы и последовательный режим legacy.
GUI запрашивает каталог файла `project` в политике только при использовании
sonar.scan; обновлённую политику по-прежнему нужно принять в GUI.

Итоговый полный `cargo test -- --test-threads=1`: 730 passed, 0 failed,
4 прежних ignored; отдельно в этом же прогоне 16 process integration scenarios — PASS.
Один промежуточный параллельный прогон при сборке имел сбой проверки маркера
100-миллисекундной отмены процесса; отдельный и итоговый прогоны прошли.
Проверки: 14 сценариев graph scheduler, 13 проверок политики, интеграционный
тест публикации ошибки Sonar во время выполнения реального адаптера подготовки,
проверки сохранённого graph resume. Clippy all-targets `-D warnings` — PASS.
GUI: 747/749 в полном доступном прогоне; два сбоя удаления временных каталогов
прошли отдельный повтор. Повтор этих двух тестов и пяти Packaging — 7/7 PASS;
native smoke опубликованного GUI — 1/1 PASS.

Первый отдельный анализ (`9eb42e6f-b3dc-4843-86b6-8ee722784257`) прошёл проверку
корня, но получил HTTP 401: токен в локальном игнорируемом `.env` был неверным.
Он заменён ранее созданным project analysis token после проверки его валидности.
Повтор новым Windows CLI: `2fc17918-f720-4722-9a45-8006c552f6e0`, exit 0,
48 секунд; CE task `f6935d1d-6334-410f-b97a-1f70a802d91d` — SUCCESS;
cleanup=clean, токен отсутствует в логах и результате. Ссылка:
`http://192.168.1.59:9000/dashboard?id=v8_ci_gitlab&branch=develop`.
Полный pipeline 1С после исправления повторно не запускался.

Стандартный релиз 0.1.19 пересобран; SHA256 sidecars и 16 записей ZIP проверены:

- Windows CLI: `df15cf504faf24a726758064d866b4b35be070c650176d0972e5ebf7106c1847`.
- Windows GUI: `acf63544a3b7cd483db90cb7af2b58fc51d64988a6abf01d77b2ebbe74e06b42`.
- Linux GNU: `221a7272926d79d647741ad44d649f0de927a3511e2877339dbfeb92e2003733`.
- Linux musl: `1e78fd9754f89756a9bcfb1a5fe52fd76f16be24e9d79be1702c843a3ad7e827`.
- ZIP: `402b232c96596a10ac52b6848277ae63a76c1d5197e6df86ea9f8e79feff7aa4`.

Журналы: `build/sonar-scheduler-tests-final.log`, `build/sonar-scheduler-gui-tests.log`,
`build/sonar-scheduler-gui-recheck.log`, `build/sonar-scheduler-native.log`,
`build/sonar-scheduler-release.log`, `build/sonar-scheduler-probe/run-verified.log`.
### Регрессия резервирования из GitLab job 168

Job 168 (pipeline 38) подтвердил параллельный старт Prepare и Sonar: Sonar
завершился успешно, Prepare остановился с `prepare.reservation` до операций с базой.
Обход shared lock root ошибочно десериализовал `<hash>.owner.json` как
`DurableReservation`. Исправлен общий обход `ReservationStore::with_record`:
читаются только `<64 lowercase hex>.json`, включая legacy-записи.
Повреждённая настоящая запись по-прежнему блокирует резервирование.

Перед исправлением воспроизведены два падения: прямое резервирование после
реального `lock::acquire` и managed RunStore с таким же служебным файлом.
Регрессии проверяют mutation/verify/release, отказ чужому владельцу, повторное
резервирование и неизменность sidecar. Два ревьювера одобрили итоговую правку.
Полный Windows Rust-прогон: 732 passed, 0 failed, 4 ignored; Clippy,
`cargo fmt --check` и `git diff --check` прошли.

Дополнительно Linux GNU release tests: continuation 34/34, reservation 7/7.
Стандартный `build-release.ps1` завершился успешно; проверены четыре бинарника,
SHA-256 sidecars и ZIP (16 файлов). Исправленный musl CLI установлен на dockerman:
`3d0bf145f6411fa89f9b3dc2bd176c33794a4d6b496e90bc8c452cff755394f0`.
Хеш проверен на host и через `/proc/<runner-pid>/root` по пути, видимому runner.
Runner online, paused=false, StartedAt не изменился; activation lock удалён.
Backup: `/srv/v8-ci-gitlab/tools/v8-ci.backup-0.1.19-20261026-173111`.
Первый перенос shell-части установщика остановился до замены из-за CRLF;
после проверки старого хеша строки нормализованы в LF, повторная установка успешна.
Полный GitLab/1C pipeline после этой установки ещё не запускался.
Журналы: `build/reservation-{regression-red,integration-red,full-tests,linux-tests,clippy,release,deploy-retry}.log`;
фактическое состояние: `build/reservation-deploy-verified.json`.

### Восстановление progress параллельного исполнителя

После переноса Prepare и Sonar в graph workers обнаружена потеря поминутного
`Step running`. Добавлен общий observer для первой и повторных попыток:
первое сообщение через 60 секунд, elapsed отсчитывается отдельно для каждой
попытки, завершение имеет приоритет над таймером. Ожидание не удерживает RunStore
mutex, отмена продолжает штатное освобождение ресурсов исполнителем.

Регрессия полного graph scheduler с управляемым временем проверяет два активных
этапа, две минуты Prepare, завершение Sonar через минуту и отсутствие сообщений
после завершения. До правки она падала из-за отсутствия `Step running`.

Дополнительно исправлен перенос `progress_message` из PipelineStepExecutor
worker в общий ProgressReporter: ссылка Sonar и Test summary теперь выводятся
один раз перед `Step completed`. Реальный composition lifecycle test воспроизвёл
потерю summary до исправления; после исправления 4/4 lifecycle tests прошли.
Два ревьювера одобрили изменения. Полный Rust-прогон: 733 passed, 0 failed,
4 ignored; Clippy, fmt и diff checks прошли.

Аудит не выявил новых потерь timeout/cancel/cleanup в перенесённых Prepare/Sonar.
Известные прежние отличия graph, не исправлявшиеся здесь: отсутствует часть
сообщений отдельных попыток; таймаут VA на уровне runner не ограничивает всё
восстановление базы. Это не подтверждение полного отсутствия прочих дефектов.
Логи: `build/heartbeat-{red,green,full-tests,clippy,release}.log`.
Linux GNU release regression heartbeat: 1/1 passed (`build/heartbeat-linux.log`).
Стандартная release-сборка завершилась успешно; четыре бинарника и их SHA-256,
а также ZIP (16 entries) проверены. Установка этой сборки на dockerman/homelander
в рамках задачи восстановления progress не выполнялась.
