# GitLab System CA Implementation Plan

> **For agentic workers:** REQUIRED SUB-SKILL: Use superpowers:subagent-driven-development (recommended) or superpowers:executing-plans to implement this plan task-by-task. Steps use checkbox (`- [ ]`) syntax for tracking.

**Goal** — Доверять корпоративным CA при публикации GitLab с включённой проверкой TLS.

**Architecture** — Загрузить системный набор только в конструкторе проверяющего GitLab-клиента. Использовать существующий builder и один клиент для всей публикации.

**Tech Stack** — Rust, reqwest 0.12.28 с rustls, rustls-native-certs 0.8, GitLab CI.

**Spec** — [Дизайн](../specs/2026-11-23-gitlab-system-ca-design.md).

## Ограничения

- Ветка `fix/gitlab-system-ca`. Поведение TLS для GitFlic и других интеграций, схема YAML и конфигурация рабочего runner сохраняются.
- При `false` читать системные CA до `.build()`. При `true` сохранить прежний режим. Сохранить проверку цепочки и имени, таймауты, проверку origin и запрет перенаправлений.
- При ошибке чтения или отсутствии пригодных CA вернуть `release.configure` с фиксированной диагностикой. При успешном чтении пропускать несовместимые записи DER среди пригодных.
- Проверить реальную публикацию через `continue` в проекте `otus/v8_ci_gitlab` на runner `.59`.

## Задача 1. GitLab-клиент

Файлы `Cargo.toml`, `Cargo.lock`, `src/integrations/mod.rs`, `src/integrations/gitlab.rs`, `src/integrations/gitlab_tls_tests.rs`, тестовые сертификаты в `tests/fixtures/tls/`.

- [ ] Добавить тестовый TLS-сервер с цепочкой leaf → нижний CA → верхний CA → Root CA. Сервер отдаёт лист и нижний CA. Подавать тестовый набор как системный через изолированный дочерний процесс с `SSL_CERT_FILE` и без унаследованного `SSL_CERT_DIR`. Набор из Root CA и верхнего CA, только верхний CA и верхний CA с несовместимой записью DER дают HTTP 401 на мок-сервере. Только Root CA, посторонний CA и несовпадение SAN при доверенной цепочке дают отказ TLS до HTTP. Недоступный набор и набор без пригодных CA дают `GitLabSystemCa` до соединения. Проверить, что стандартный клиент отклоняет ту же цепочку, а режим обхода с недоступным хранилищем достигает ответа сервера.
- [ ] Запустить тесты с фильтром `cargo test gitlab_tls_tests` и подтвердить, что новый положительный тест падает на текущем TLS-клиенте.
- [ ] Добавить прямые зависимости `rustls-native-certs = "0.8"` и `rustls 0.23` с существующим набором features rustls. Сохранить features reqwest. В `BoundedHttpClient::new_for_gitlab` при `false` загрузить системный набор штатным методом, проверить DER через `rustls::RootCertStore::add` и передать пригодные записи в общий builder до `.build()`. `reqwest::Certificate::from_der` в режиме rustls откладывает проверку до `.build()`. Ошибку загрузчика или отсутствие пригодных записей вернуть как `IntegrationError::GitLabSystemCa` с текстом из дизайна. Оставить существующий путь `release.configure` в `src/composition.rs`.
- [ ] В `GitLabPublisher::for_local_test` строить сразу локальный клиент вместо создания и замены производственного. Переиспользовать проверку проекта и нормализацию URL. Проверить HTTP-мок в дочернем процессе с недоступным `SSL_CERT_FILE`.
- [ ] Запустить `cargo test --locked gitlab_tls_tests`, `cargo fmt --check`, `cargo test --locked` и `git diff --check`. Проверить положительные, отрицательные и существующие тесты обхода, origin и редиректов. Зафиксировать исправление коммитом с префиксом `fix:`.

## Задача 2. Сборка и приёмка на GitLab

- [ ] Из корня v8-ci выполнить `.\build-release.ps1`. Проверить оба Linux-бинарника, оба Windows EXE, SHA-256 и архив.
- [ ] В `F:/1C/Projects/v8_ci_gitlab` подготовить диагностическую ветку от `develop`. Зафиксировать `insecure_skip_tls_verify: false` в YAML до создания handoff. Поместить проверяемый Linux-бинарник под `trusted_tool_roots` из действующей политики runner `$V8_CI_POLICY`, отдельным обычным файлом без симлинков и права записи группы или остальных, принадлежащим UID job. Сверить SHA-256 с локальной сборкой. Задать один абсолютный `V8_CI_BIN` для bootstrap, начального сегмента, обоих продолжений и cleanup. `continue` проверяет канонический путь, версию и SHA-256 начального бинарника.
- [ ] Сверить SHA-256 отпечаток `Intermediate CA 01` в наборе CA, который реально читает runner-контейнер на `.59`. Учесть `SSL_CERT_FILE` и `SSL_CERT_DIR`. Использовать полный штатный набор контейнера без диагностической подмены CA.
- [ ] Запланировать два независимых запуска с новым handoff и двумя уникальными тегами на один проверенный коммит диагностической ветки. Выбрать теги под действующим правилом защиты и в формате CF из `release_cf_name`: четыре числовых компонента через точку или подчёркивание, допускается начальное `v` или `V`. Проверить `CI_COMMIT_REF_PROTECTED=true` и доступность штатных защищённых переменных в job без вывода значений. Использовать путь `v8_ci` → `release_tag` → `cleanup_tag`: начальный сегмент `--through v8.prepare`, затем `continue --through release.publish` с handoff из того же pipeline. Этот путь сохраняет штатную очередь и очистку ИБ, а публикация тега обходит очистку snapshot-релизов.
- [ ] В первом запуске передать заведомо недействительный `CI_JOB_TOKEN` только в окружение команды продолжения. Первый запрос издателя — `PUT` CF в Generic Package Registry с заголовком `JOB-TOKEN`. Штатный `GITLAB_API_TOKEN` должен быть доступен уже при разрешении конфигурации. Проверить очищенное от секретов сообщение `remote service returned 401 Unauthorized` в журнале шага `release.publish`. Общий статус job допускает `allow_failure`, а публикационный `result.json` не сохраняет причину отказа. Проверить отсутствие пакета и релиза для этого тега и выполнение `cleanup_tag`.
- [ ] Во втором запуске оставить штатные CI-токены. Проверить успешное состояние `release.publish` и результат `Published` с `uploaded: true`. Получить SHA-256 исходного CF из файла в managed run до cleanup и сохранить только хеш в диагностическом артефакте. Handoff не переносит CF. Скачать CF и checksum по ссылкам тестового релиза, сверить SHA-256 скачанного файла с опубликованным checksum и хешем исходного файла. Проверить выполнение `cleanup_tag`, сохранить ссылки на pipeline и релиз.
