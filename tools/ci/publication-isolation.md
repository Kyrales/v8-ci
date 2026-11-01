# Публикация артефактов через controller

Сборки v8-ci и Merilo могут записывать только свой каталог staging.
`artifacts.py publish` сохраняет прежний CLI, но передаёт публикацию controller.
Он сверяет principal, репозиторий и выполняющееся задание с GitHub API, копирует
байты в новые файлы и вычисляет манифест и контрольные суммы. Final-файлы,
манифесты, receipts и родительские каталоги недоступны сборкам для изменения.

`checkout_sha` сообщает helper после локальной проверки Git; это диагностическая
метаданная, а не доказательство авторизации controller. Для авторизации используется
source SHA из доверенного API snapshot и фактический job/runner/principal.

## Учётные записи и каталоги

| Проект | Linux runner | Windows user/task | SFTP |
|---|---|---|---|
| v8-ci | v8-ci-worker | ci-v8-ci-build / V8CiRunnerSession-v8-ci | v8-ci-sftp |
| Merilo | merilo-worker | ci-merilo-build / V8CiRunnerSession-merilo | merilo-sftp |

Windows: `C:/ProgramData/V8CiProjects/v8-ci` и `.../merilo` содержат раздельные
requests, keys, sessions, runtime, HOME/TEMP и кеши Cargo, Rustup, NuGet, .NET.
Общие toolchain и runner template доступны сборкам только на чтение.
Старый ci-build больше не запускает runner; его account/autologin не меняются.
Глобальная блокировка остаётся общей: одновременно работает одна Windows-сессия.

На homelander:

- `data`, `meta`: controller-owned, группа читателей без записи;
- `staging/<repository>`: запись только producer/SFTP своего проекта и controller;
- `responses/<repository>`: controller-owned, чтение только своего проекта;
- Linux контейнеры видят общий том read-only и собственный staging read-write.

Windows передаёт запрос в проектный SFTP inbox. Controller отвечает в защищённом
responses. Helper возвращает успех после commit и сверки хешей, иначе сообщает
ошибку либо timeout. Новый listener/сетевой сервис публикации не добавляется.

## Повтор публикации и legacy

Final namespace сохраняется. Commit использует `renameat2(RENAME_NOREPLACE)`;
повтор того же upload возвращает первоначальный результат. Другой upload не
перезаписывает комплект. Изменение staging через старый fd не меняет final.

Controller-owned receipt привязывает манифест к final namespace и его digest.
Receipt обязателен в Linux verify/fetch и Windows SFTP fetch, включая старые maps.
Миграция копирует legacy в новые inode и помечает `legacy_unverified`. Они остаются
на прежних путях, но требуют независимого подтверждения или полного rerun для fetch.
Пересчёт хеша старого файла не доказывает его подлинность.

Retention final остаётся 7 дней с проверкой terminal jobs и pins. Staging/ответы
старше 7 дней очищаются только когда у соответствующего проекта нет активных
заданий. Неполный snapshot запрещает cleanup. Root-only migration backup хранится
отдельно от рабочего retention и удаляется администратором после приёмки.

## Порядок переключения

Скрипты привязаны к существующим homelander/VM207. Перед серверными командами
прочитать локальный docker skill и актуальный реестр серверов, использовать pinned
OpenSSH. На сервер передаётся полный согласованный набор файлов tools/ci.

1. Проверить отсутствие выполняющихся jobs обоих проектов. Включить maintenance,
   дождаться завершения Linux/Windows Worker. Остановить оба Linux контейнера.
2. Сохранить root/admin-only backup state/config/code, SSH config, Windows ACL,
   task definitions и helper configuration. Пароли и приватные ключи не выводить.
3. На Windows выполнить `isolate-windows.ps1 -DryRun`, затем основной скрипт.
   Он выводит только public keys и SID для двух проектов. Сохранить JSON в
   защищённый административный файл, передать его на homelander.
4. На homelander выполнить `isolate-homelander.py` без `--apply` для проверки.
   Затем `--apply --public-keys-json <admin-only-file>`: drain/backup, новые
   SFTP principals, отзыв старого ключа/соединений, новые mounts и миграция data.
   При активном ssh.socket используется stop/start двух listener units вместе,
   а не HUP. Текущий административный канал должен сохраниться; проверить новый.
5. Скрипт оставляет controller в maintenance и Linux контейнеры остановленными.
   Проверить новые SSH/SFTP входы, ACL под фактическими project SID/UID и отсутствие
   записи final/чужого staging/чужих ключей и кешей. Приватные ключи не копировать.
6. Синхронизировать cache env обоих workflow с проектными путями. Проверить команды,
   build/transfer/fetch/verification/publication path; не запускать новый тег.
7. Запустить оба Linux контейнера с `--no-build --pull never --force-recreate`,
   выключить maintenance, вернуть retention timer. Проверить health и GitHub online.
8. Выполнить оба GUI workflows и Merilo release dispatch без публикации. Проверить
   hashes/receipts, Session 0 cleanup, retention dry-run и штатный idle shutdown.

`migrate-artifacts.py` по умолчанию только инвентаризует данные. После успешного
переключения повторная миграция возвращает `already_applied`. При прерывании между
копированием и переключением остаётся `.publication-migration-journal.json` с
именами закрытого prepared tree и backup. Автоматически продолжать незавершённую
миграцию нельзя: проверить указанные каталоги, matching state/config и восстановить
либо завершить переключение в maintenance. Не возвращать сборкам write-доступ
к legacy/final даже при откате кода. Прежде чем открывать CI, повторить проверки.

Отдельное замечание PR #3 о назначении GitHub runner недоверенному job требует
отдельного исправления; защита публикации не доказывает, что оно устранено.
