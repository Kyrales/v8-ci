---
name: releasing-v8-ci
description: Use when committing, tagging, publishing a GitHub Release, or installing a released v8-ci binary on the GitFlic Runner at docker145/homelander.
---

# Выпуск и установка v8-ci

## Контекст

- Локальный репозиторий: `F:\1C\Projects\v8-ci`.
- Релизы публикуются в `Kyrales/v8-ci` на GitHub, не в GitFlic.
- Portable-артефакты собирает `.github/workflows/portable.yml` после push тега `v*`.
- На Linux Runner устанавливается `v8-ci-x86_64-unknown-linux-musl.tar.gz`.
- Административный комплект Runner находится в `/srv/gitflic-runner/tools`.
- Целевой сервер определяется через skill `docker` по alias `docker145` или `homelander`. Не дублировать IP, host key и путь к PPK в этом skill: всегда брать актуальные значения из реестра `docker`.

Сначала полностью прочитать `AGENTS.md`. При изменении `CHANGELOG.md` использовать проектный skill `maintaining-changelog`. Для любой операции с `homelander` использовать skill `docker` и перед каждой операцией заново читать его `references/servers.md`.

## Полномочия

Commit, push, tag и GitHub Release выполнять только по прямому запросу пользователя. Обновление `homelander` — отдельная серверная мутация: после read-only discovery показать точные команды, backup/rollback и риски, затем получить отдельное подтверждение. Уже выданное разрешение на release не заменяет подтверждение серверной мутации.

## 1. Подготовка commit

Работать из `F:\1C\Projects\v8-ci`.

1. Проверить `git status --short`, ветку, diff и `AGENTS.md`. Не включать чужие изменения.
2. Определить версию по `Cargo.toml`, `Cargo.lock`, `CHANGELOG.md`, локальным/remote-тегам и `gh release list`. Не угадывать новый номер и не перезаписывать опубликованный тег.
3. В секции выпуска `CHANGELOG.md` описать наблюдаемый пользовательский результат и поставить фактическую дату выпуска.
4. Перед commit выполнить релевантные тесты, `cargo fmt --all -- --check`, `cargo clippy --locked --all-targets --all-features -- -D warnings` и `git diff --check`.
5. Полный `cargo test --locked --all-targets --all-features` запускать, когда среда поддерживает системные тесты. Если Windows запрещает создание reparse point с кодом `1314`, отдельно подтвердить целевые тесты и явно сообщить, что полный suite не зеленый; не маскировать это как успех.
6. Просмотреть staged diff, создать один scoped commit и убедиться, что рабочее дерево чистое.

## 2. GitHub Release

Перед публикацией проверить, что версия одинакова в `Cargo.toml`, `Cargo.lock` и заголовке `CHANGELOG.md`.

1. Убедиться, что remote tag и release отсутствуют.
2. Push рабочей ветки выполнить только если это разрешено запросом.
3. Создать аннотированный тег на точном проверенном commit:

   ```powershell
   git tag -a vX.Y.Z -m "vX.Y.Z" <commit-sha>
   git push origin vX.Y.Z
   ```

4. Найти запущенный workflow `portable.yml` и дождаться terminal result через `gh run watch <run-id> --exit-status`.
5. Проверить, что Linux GNU, Linux musl, Windows и job `release` завершились успешно.
6. Проверить GitHub Release: не draft, не prerelease, тег указывает на ожидаемый commit, опубликованы архив и `.sha256` для всех трех targets.
7. Скачать musl-архив и checksum в игнорируемый каталог `target/release-verify-vX.Y.Z`, затем выполнить:

   ```bash
   sha256sum -c v8-ci-x86_64-unknown-linux-musl.tar.gz.sha256
   tar -tzf v8-ci-x86_64-unknown-linux-musl.tar.gz
   tar -xzf v8-ci-x86_64-unknown-linux-musl.tar.gz -C smoke
   ./smoke/v8-ci --version
   ```

Не обновлять Runner, пока release workflow, состав assets, checksum и версия извлеченного бинарника не подтверждены.

## 3. Discovery на homelander

Выполнять только read-only Plink-вызов с literal connection values из актуального реестра `docker`.

Проверить:

- `/srv/gitflic-runner/tools/v8-ci --version`;
- `version=` и `releases_url=` в `v8-ci-release.properties`;
- наличие, владельца и права `install-v8-ci.sh`, бинарника и manifest;
- наличие `/srv/gitflic-runner/secrets/sppr.env`, не читая и не выводя его содержимое;
- статус `gitflic-runner-linux-145`;
- отсутствие активного процесса `v8-ci` и незавершенных job по свежим логам;
- свободны ли точные имена backup-файлов.

Если job активна, не обновлять бинарник между стадиями. Дождаться ее завершения либо остановиться и сообщить пользователю.

## 4. План установки и подтверждение

Перед мутацией показать полный локальный PowerShell-вызов Plink согласно skill `docker`. Внутри remote-команды использовать этот порядок:

1. Остановить `gitflic-runner-linux-145`, чтобы новая job не стартовала во время замены.
2. Скопировать текущие бинарник и manifest в уникальные backup-файлы с исходной версией и датой.
3. Установить trap: при любой ошибке восстановить оба backup-файла и запустить Runner.
4. Изменить только `version=` в `/srv/gitflic-runner/tools/v8-ci-release.properties`.
5. В subshell загрузить `/srv/gitflic-runner/secrets/sppr.env` и выполнить штатный установщик:

   ```bash
   cd /srv/gitflic-runner/tools
   ./install-v8-ci.sh linux ./v8-ci ./v8-ci-release.properties
   ```

6. Проверить точную строку `v8-ci X.Y.Z`.
7. Снять trap и запустить Runner.

Риск — краткая недоступность Runner. Откат — восстановление backup бинарника и manifest с последующим запуском контейнера. Если цель, версия, команды или способ отката изменились после подтверждения, показать новый план и запросить новое подтверждение.

## 5. Проверка после установки

Отдельным read-only Plink-вызовом проверить:

- фактическую версию бинарника и `version=` manifest;
- владельца, права, размер и SHA-256 нового бинарника и backup;
- `docker inspect` целевого Runner: `running=true`, `exit=0`, новый `StartedAt`;
- свежие логи запуска: приложение Runner стартовало без ошибок;
- локально: commit, remote branch, annotated tag, release URL и успешный workflow SHA.

Не объявлять обновление успешным только по exit code установщика. Не удалять backup в рамках выпуска. Не запускать пользовательский GitFlic pipeline, если пользователь оставил этот шаг за собой.

## Стоп-условия

Остановиться без догадок, если release asset/checksum отсутствует, tag указывает не на ожидаемый commit, host key не совпадает, authentication не проходит, идет job, installer или secret env отсутствует, версия после установки не совпала либо Runner не поднялся. После серверной ошибки выполнять только предусмотренный подтвержденным планом rollback и read-only диагностику.
