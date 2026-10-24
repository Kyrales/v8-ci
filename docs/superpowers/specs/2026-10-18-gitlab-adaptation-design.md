# Адаптация EDT-проекта к GitLab

## Назначение

Сделать независимую GitLab-копию EDT-проекта по адресу
`F:\1C\Projects\v8_ci_gitlab`, связанную с репозиторием
`https://gitlab.kpkrs.ru/otus/v8_ci_gitlab`, и запускать в ней тот же
контур подготовки информационной базы, YAxUnit, Vanessa Automation, отчётов и
релизных артефактов, который сейчас используется в GitFlic-проекте.

Исходный checkout `F:\1C\Projects\otus_JenkinsExample_EDT` и его GitHub remote
не изменяются.

## Цели

1. Добавить в `v8-ci` рабочий источник `--ci-context gitlab` в ветке
   `feature/09_adapt_gitlab`.
2. Сформировать отдельную копию проекта `v8_ci_gitlab` с GitLab CI-конфигурацией.
3. Запускать GitLab Runner на `dockerman` (`192.168.1.59`) тем же способом,
   который обеспечивает GitFlic staged-run: все continuation jobs получают
   один `runner_instance_id`, общий durable state и общий Docker workspace.
4. Разместить Docker Registry на `dockerman` и использовать его для
   закреплённого CI-образа 1С/EDT/v8-runner.
5. Поднять на `dockerman` отдельный Allure Docker Service для проекта
   `v8_ci_gitlab` по готовой [Compose-схеме v8-ci](../../../examples/allure/compose.yaml),
   перенесённой из `sppr-allure`, с отдельным project storage, healthcheck
   и доступом из runner. Настройка описана в [инструкции Allure](../../allure-docker.md).
6. Передавать между jobs только handoff и необходимые CI artifacts, сохраняя
   продолжение `v8-ci` через `validate`, `run` и `continue`.
7. Проверить реальный pipeline в GitLab, включая тестовый branch и tag-маршрут.
8. Сделать `develop` веткой по умолчанию проекта GitLab и единственным
   штатным branch-маршрутом с формированием релиза; остальные ветки выполняют
   проверки и отчётность без публикации релиза.
9. Собрать CI image для `v8_ci_gitlab` в registry на `dockerman` и добавить
   воспроизводимый скрипт обновления image на `dockerman` из текущего checkout
   разработчика, с публикацией только после локальных smoke/contract checks.
10. Добавить `deploy-v8-ci-dockerman.cmd` и `.ps1` по образцу deploy для 145:
    стандартная release-сборка, передача Linux musl бинарника, проверка версии
    и SHA-256, атомарная установка в `/srv/v8-ci-gitlab/tools`, backup и rollback.

## Не входит в первую итерацию

- изменения бизнес-кода и метаданных исходного EDT-проекта;
- перенос Jenkins/GitFlic-конфигурации в исходный checkout;
- автоматическая публикация контейнеров наружу или открытие registry в Интернет;
- остановка существующих приложений или Docker-сервисов на `dockerman`;
- перенос секретов в Git.

## Решения и ограничения

### GitLab context

`v8-ci` должен принимать стандартные GitLab переменные:
`CI_SERVER_URL`, `CI_PROJECT_NAMESPACE`, `CI_PROJECT_NAME`,
`CI_PIPELINE_ID`, `CI_PIPELINE_IID`, `CI_JOB_NAME`, `CI_COMMIT_SHA`,
`CI_COMMIT_REF_NAME`, `CI_COMMIT_TAG`, `CI_PIPELINE_SOURCE`,
`CI_PROJECT_URL`, `CI_PIPELINE_URL` и `GITLAB_USER_LOGIN`.

Контекст получает `provider: gitlab`, нормализованный project identity
`https://gitlab.kpkrs.ru/otus/v8_ci_gitlab`, branch/tag kind и pipeline URL.
`pipeline_url` берётся только из непустого `CI_PIPELINE_URL`; `CI_PROJECT_URL`
не подменяет URL pipeline и используется для проверки project origin.
`GITLAB_USER_LOGIN` optional. `CI_COMMIT_TAG`, если задан, обязан быть равен
`CI_COMMIT_REF_NAME`, иначе context отклоняется.
GitFlic-путь и его переменные остаются совместимыми.

### Pipeline

Копия проекта получает `.gitlab-ci.yml` со стадиями и семантикой, эквивалентными
рабочему GitFlic Linux YAML. При этом исходный `otus_JenkinsExample_EDT` имеет
более простой `v8ci.yaml`: в нём нет `ci-linux`, `ci-develop`,
`report.publish`, `release.publish` и `notify.send`. Эти pipeline definitions
нужно явно добавить в копию, сохранив её собственные тестовые теги
`Поступление1`/`Поступление2`.

Jobs и маршруты:

- обычная ветка: `bootstrap -> v8_ci -> report_publish -> notify_send -> cleanup`;
- `develop`: `bootstrap -> v8_ci -> report_publish -> release_develop -> notify_send_develop -> cleanup_develop`;
- tag: `bootstrap -> v8_ci -> release_tag -> cleanup_tag`;
- автоматически созданные `snapshot-*` tags не запускают новый pipeline;
- `develop` назначается default branch в GitLab; release для branch выполняется
  только на нём. Любая другая branch, включая feature/test branch, не создаёт
  Release и не загружает CF в Generic Package Registry;
- AI-review из GitFlic не переносится: в исходном EDT-проекте нет его скриптов,
  credentials и control branch. GitLab pipeline не должен считать этот
  subsystem доступным; обычный pipeline запускается без `AI_REVIEW_REQUESTED`.

Каждый downstream job получает только нужный handoff через `needs`, задаёт
`GIT_STRATEGY: empty`, использует тот же runner tag и не переносит prepared ИБ
через artifacts. `notify_send*` вызывает native `notify.send`, когда настроен
Telegram, и не блокирует обычную тестовую ошибку при успешной публикации
результата; ошибки транспорта остаются infrastructure failure.

Обычная ветка запускает подготовку, YAxUnit, Vanessa Automation, публикацию
Allure и уведомление. Ветка `develop` дополнительно собирает CF и выполняет
release/notify. Git tag запускает release-маршрут. Каждый continuation-job
использует `GIT_STRATEGY: empty`, зависит от предыдущего handoff artifact и
работает на том же физическом runner. Подготовленная ИБ не передаётся
artifacts: она остаётся в общем durable state/workspace runner.

GitLab-версия сохраняет release-контракт GitFlic: `v8.make.cf` создаёт CF и
`.sha256`, `release.publish` загружает оба файла в GitLab Generic Package
Registry, создаёт или reconciles GitLab Release и добавляет download-ссылки.
Для branch snapshots сохраняются текущий и ещё четыре последних snapshot
(`snapshot_retention: 5`); version tags retention-очисткой не удаляются.
Job artifacts используются только для handoff, диагностики и evidence.
Docker Registry на `dockerman` используется только для Docker-образов.

### CI image lifecycle

CI image проекта публикуется в отдельный путь registry на `dockerman` и
используется по immutable tag/digest в `v8ci.yaml` и GitLab variables. В копии
проекта должен быть операторский скрипт (PowerShell для запуска с Windows и
передачи контекста на `dockerman`, либо эквивалентный проверяемый wrapper),
который:

1. фиксирует исходный Git SHA, версию `v8-runner`, базовый image и итоговый tag;
2. собирает image на `dockerman` из текущего checkout без секретов в build
   context;
3. выполняет smoke/contract checks, проверяет наличие `v8-runner`, EDT/1С
   инструментов и запуска `v8-ci --help`;
4. загружает image в dockerman registry, получает digest и обновляет только
   явно заданную GitLab variable/локальный deployment manifest;
5. сохраняет предыдущий tag/digest и позволяет откатиться на него одной
   командой.

Сборка публикует новый уникальный тег, сохраняя старый digest. Скрипт не меняет активный image во время pipeline: активация выполняется
   после drain/паузы runner и с тем же lock, который защищает CI image в
   GitFlic-схеме. В GitLab pipeline image всегда разрешается по digest, а
   `latest` не используется.

### Runner, registry и Allure

На `dockerman` должны появиться отдельные каталог/compose-конфигурации,
постоянный volume registry, ограниченный порт и runner с уникальным тегом
`linux-docker-dockerman`. Runner получает только нужные masked/protected
переменные GitLab и доступ к Docker socket. Тестовый ref должен быть protected
либо использовать отдельный непубличный набор переменных с теми же правами;
обычная незащищённая ветка не получает production secrets. Registry не
публикуется наружу без отдельного решения по TLS, DNS и firewall.

Runner использует shell executor внутри отдельного контейнера с persistent bind
mounts и `concurrent = 1`. Host/container paths фиксированы: `/srv/v8-ci-gitlab/work`,
`/srv/v8-ci-gitlab/state`, `/srv/v8-ci-gitlab/exports`,
`/srv/v8-ci-gitlab/locks`, `/srv/v8-ci-gitlab/tools`; `runner_instance_id`
задаётся конфигурацией runner и не меняется между jobs.

Для Linux-копии нужен отдельный `v8-ci-policy.yaml`: Windows-пути,
`runner_instance_id`, `managed_state_roots`, `ci_export_roots`,
`durable_lock_root`, `trusted_tool_roots` и `allowed_env` из исходного проекта
нельзя переносить без изменений. Policy должна разрешить GitLab и Allure
переменные и абсолютные host/container roots, согласованные с runner.

Allure запускается по [examples/allure/compose.yaml](../../../examples/allure/compose.yaml)
и [examples/allure/.env.example](../../../examples/allure/.env.example).
Порядок запуска, подключения `report.publish`, проверки и сохранения истории
описан в [docs/allure-docker.md](../../allure-docker.md).
Схема повторяет `sppr-allure` на `192.168.1.145`: API `2.44.0`, UI `7.0.0`,
healthchecks, `restart: unless-stopped` и история последних 25 отчётов.

Для отдельного контура используется `COMPOSE_PROJECT_NAME=v8-ci-gitlab`
и собственный volume проектов; storage `sppr` не переиспользуется.
Предлагаемые настройки для `dockerman`: bind `192.168.1.59`, API `5050`,
UI `5252`, публичный API URL `http://192.168.1.59:5050`.
Адреса и свободные порты проверяются перед развёртыванием; DNS/TLS фиксируются
по результатам discovery. `ALLURE_SERVICE_URL` задаётся корнем API без
суффикса `/allure-docker-service`. Allure project ID формируется по той же
схеме разделения веток, что в GitFlic; имя GitLab-репозитория `v8_ci_gitlab`
при этом не меняется. Публикации в один project ID используют общий
`ALLURE_LOCK_ROOT`, разрешённый административной policy.

## Проверки

- unit tests для GitLab context и CLI enum;
- staged-проверка `v8-ci validate --staged --through v8.test.va --ci-context gitlab`
  на синтетическом наборе GitLab env;
- локальная проверка `.gitlab-ci.yml` и `v8-ci` plan/validate;
- сборка и тесты EDT через `v8-runner` в GitLab pipeline;
- проверка artifacts, handoff, cleanup и exit-кодов;
- проверка, что исходный checkout не изменился;
- после инфраструктурных изменений: статусы runner/registry, healthcheck,
  свежие логи, pull тестового CI-образа и healthcheck Allure API/UI.
- проверка default branch `develop`, отсутствия release на feature branch и
  наличия release/CF/checksum на `develop` и tag;
- запуск скрипта обновления CI image с текущего ПК, проверка digest в registry,
  повторный pull runner-ом и проверка documented rollback на предыдущий digest.

## Критерии готовности

Работа считается выполненной только когда GitLab project settings и runtime
проверены фактически:

- `develop` существует, является default branch и содержит итоговую копию;
- push в feature branch автоматически создаёт pipeline с проверками, Allure и
  cleanup, но без `release.publish`/CF/Release;
- push в `develop` создаёт расширенный pipeline с CF, checksum, Generic Package
  публикацией и GitLab Release;
- push annotated tag создаёт tag release-маршрут с теми же артефактами;
- pipeline jobs выполняются на зарегистрированном `dockerman` runner, а
  continuation jobs сохраняют один `runner_instance_id` и общий durable state;
- CI image доступен в registry по проверенному digest, а update-script с
  рабочего ПК обновляет его и документированно возвращает предыдущий digest;
- Allure API/UI доступны, отчёт проекта публикуется и история сохраняется;
- исходный `otus_JenkinsExample_EDT` не получил изменений или нового remote.

## Риски и откат

- До мутаций на `dockerman` выполняется отдельное read-only discovery и
  предоставляется точный план с командами, backup и rollback.
- Неизвестные GitLab URL/token/runner registration данные не угадываются.
- Откат проекта — удаление/отключение GitLab pipeline и удаление отдельной
  копии; исходный checkout не затрагивается.
- Откат Docker-инфраструктуры — остановка только созданных compose-сервисов и
  сохранение registry volume до отдельного подтверждения удаления.

## Параметры развёртывания

- GitLab project ID 2, default branch `develop`, project runner ID 1;
  регистрация через API и локальный `.env`, секреты не входят в Git.
- Registry доступен Docker daemon на `127.0.0.1:5051`; runner использует тот же
  daemon через socket. Allure API: `192.168.1.59:5050`, UI: `192.168.1.59:5252`.
- Образ `127.0.0.1:5051/v8_ci_gitlab-ci` собирается скриптом
  `tools/ci/update-gitlab-ci-image.ps1`; `-Activate` закрепляет digest в
  `V8_CI_IMAGE`. Возврат выполняется через `set-gitlab-ci-image.ps1`.
- Отдельный project access token для Release хранится защищённой переменной
  `GITLAB_API_TOKEN`; загрузка Generic Package использует `CI_JOB_TOKEN`.
- Выделены базы `v8_ci_gitlab_prepare`, `v8_ci_gitlab_yaxunit`,
  `v8_ci_gitlab_va`, `v8_ci_gitlab_va2` на kantor2. Они создаются до первого CI.
- Контейнеры получают `ONEC_HASP_SERVER` и адреса kantor2/PostgreSQL через
  `extra_hosts`; bootstrap проверяет начальный staged-сегмент.
- GitLab `CI_JOB_NAME` не является идентичностью managed pipeline:
  название задания меняется между `run` и `continue`.
- Обновление бинарника выполняет `deploy-v8-ci-dockerman.cmd/.ps1`:
  drain/pause runner, backup, SHA/version checks, атомарная замена и откат.
  При ошибке удалённой установки runner остаётся на паузе для проверки.

Continuation jobs use GIT_STRATEGY=empty rather than preserving the shared shell checkout: GitLab clears stale handoff outputs before restoring the needed artifact. Durable run state remains under /srv/v8-ci-gitlab/state, outside the checkout. This GitLab-specific adaptation follows the documented artifact-only job strategy and prevents output-path collisions between interleaved pipelines. See https://docs.gitlab.com/ci/runners/configure_runners/#git-strategy . Project fix 74c194d; live acceptance pipeline 15.

Release publication config selects exactly one provider per project (GitFlic or GitLab). Defining both is rejected before resolving either provider's credentials, preventing cross-provider endpoint/token use. Verified by config regression test in e42df6d.


## Дополнение: общая инфраструктура v8-ci (согласовано 2026-10-18)

Runner и Registry выделяются в отдельный Compose stack `v8-ci`; stack
`v8-ci-gitlab` содержит только Allure API/UI проекта. Каноническая схема общей
инфраструктуры хранится в v8-ci/tools/docker, проектная схема Allure — в
v8_ci_gitlab/tools/ci/docker-compose.gitlab.yml. Существующие bind-каталоги
/srv/v8-ci-gitlab/{runner,registry,work,state,exports,locks,tools} сохраняются
как совместимые пути; имя каталога не задаёт владельца Compose stack.
Registry endpoint 127.0.0.1:5051, image digests, runner registration ID1 и
runner_instance_id не меняются. Новые контейнеры v8-ci-runner-1 и
v8-ci-registry-1; deploy helper проверяет новое имя runner. Allure контейнеры,
порты, история и каталоги остаются прежними. Доступ runner к другим проектам
задаётся отдельно в GitLab: существующая project registration не расширяется
автоматически. В дальнейшем один контейнер runner может обслуживать другие
разрешённые регистрации, а общий registry — другие image repositories.
Миграция выполняется без активных pipeline, с паузой runner и backup Compose.
Откат: остановить новые runner/registry без удаления данных, вернуть сохранённый
объединённый compose и запустить прежние runner/registry. После миграции нужны
проверки двух составов stack, registry digest, Allure history и реальный CI.

## Registry domain and tagged CI image (approved 2026-10-18)

Use registry2.kpkrs.ru for dockerman; registry.kpkrs.ru on135 remains unchanged. The user configures NPM manually. Publish dockerman port5051 on LAN, retain loopback and data, enable registry authentication, expose through NPM HTTPS. CI reference is registry2.kpkrs.ru/v8_ci_gitlab-ci:0.1.16 without @sha256. Internal Docker identity checks remain. Existing image build/activation helpers must support named tags and avoid replacing an active tag during a managed run. Verify authenticated push/pull, smoke test and a develop pipeline after NPM configuration.

Network access is restricted to LAN through the NPM Local Network Only access list. NPM configuration belongs to the user; no agent mutations on NPM. Registry authentication is enforced by the backend.
