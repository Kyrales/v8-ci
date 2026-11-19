# Проверка диагностики повреждения серверной ИБ

Дата: 2026-11-19. Ветка: `fix/17_infobase_corruption`, база: `093caa8`.

## Поведение

Ненулевой exit RestoreIB и подтверждённая строка платформы `Информационная база разрушена` дают `server.infobase.corrupted`. Классификатор работает на stdout/stderr реального процесса восстановления через сервер 1С. SQL-проверок и нового healthcheck нет. Успех, сигнал, неизвестный статус и ошибки процесса не классифицируются по этой строке.

Подтверждённое повреждение останавливает auth fallback и повторные попытки. Причина сохраняется в prepare, syntax, YAxUnit, VA и при продолжении запуска. Общий VA barrier сохраняет `va.block` с привязкой причин к группам. При неопределённом состоянии очистки защитный terminal reason имеет приоритет, первичное повреждение остаётся в errors исходного шага.

CLI добавляет одну строку:

```text
Infobase "otus_jenkins_example_ci_va" on "kantor2" is corrupted; RestoreIB failed, tests were not started.
Step completed: v8.test.va.1; outcome=infra-failed [server.infobase.corrupted]. Tests were not started.
```

Первая строка новая, вторая дополняет существующее сообщение. Подробная диагностика остаётся в stage log и run.json. Prepare не получает утверждения о незапущенных тестах; syntax сообщает о незапущенной синтаксической проверке.

## Автоматические проверки

Итоговый `cargo test`: **771 passed, 4 ignored, 0 failed**, 40 suites. `cargo fmt --check` и `git diff --check` прошли.

- `restore_corruption*`: stdout/stderr, BOM/CRLF, auth fallback, успех, signal/unknown, timeout/cancel, другая операция и похожая строка.
- `server_provider_corruption_survives_session_barrier`: составная ошибка восстановления/allow_sessions и освобождение блокировки.
- `corrupted_materialization*`: причина и отсутствие запуска YAxUnit, VA и syntax; редактирование секретов.
- `graph_corruption_is_not_retried_and_primary_survives_unsafe_cleanup`: запрет retry и сохранение primary при защитном terminal status.
- `mixed_va_corruption_barrier_keeps_group_causes_after_continue`: смешанные причины VA-групп, общий barrier и продолжение без повторного запуска.
- `latest_attempt_failure_does_not_resurrect_older_reasons`: используется только последняя попытка, старая причина не возвращается после успеха.
- `corruption_completion_is_concise_and_step_specific`: ровно две строки CLI, полная диагностика в артефакте.
- `public_server_corruption_has_one_explanation_and_no_restore_fallback`: публичный CLI, exit 3, один RestoreIB, отсутствие секретов и сырой диагностики в консоли.
- `corruption_survives_prepare_reconciliation_and_legacy_va_deadline`: обе ошибки, найденные ревью Sol high, воспроизведены RED и исправлены GREEN. Повторная проверка ревьюером существенных замечаний не выявила.

Дополнительный `cargo clippy --lib -- -D warnings` блокируется тремя существующими `collapsible_if` в `src/runner/effective.rs:930,942,948`; этот файл не изменён.

## Серверный стенд

Проект: `F:/1C/Projects/otus_JenkinsExample_EDT`, профиль `server`, pipeline `ci-parallel`.

Run ID: `4c866f01-b2fd-46cf-a293-4a6baa143040`, длительность 9 мин 14 с.

| Шаг | Результат |
| --- | --- |
| Prepare / RestoreIB / сборка | Успешно |
| YAxUnit | 99/99 |
| VA, группа 1 | 2/2 |
| VA, группа 2 | 2/2 |
| Syntax | 5 замечаний, 10 исключено настройками проекта |
| Cleanup | Успешно |

Итог `test-failed` вызван синтаксическими замечаниями тестового проекта. Полный отчёт: `build/v8-ci/4c866f01-b2fd-46cf-a293-4a6baa143040/results/tests/syntax/attempt-1/junit.xml` внутри тестового проекта. Повреждение реальных баз не создавалось. После запуска RAC подтвердил `sessions-deny: off` и 0 сеансов для prepare, syntax, yaxunit, va и va2.

Локальная policy для запуска отличалась от проектной только разрешённым корнем текущего debug-бинарника. Настройки и исходники тестового проекта не изменялись.

## Сборка

Применён стандартный `./build-release.ps1` без `OutputDirectory`. На машине установлен SDK 10.0.404, который по умолчанию требует ILLink 10.0.15, тогда как GUI lock-файл фиксирует 10.0.14. Для этой сборки временный MSBuild import через переменную процесса `CustomBeforeMicrosoftCommonTargets` выбирает ILLink 10.0.14. `dotnet restore --locked-mode` прошёл; зависимости и lock-файлы репозитория не изменены.

Сборка 0.1.21 завершилась успешно. Проверены Windows CLI/GUI, Linux GNU/musl, четыре SHA-256 и архив `v8_ci_v0_1_21.zip`. Все 11 файлов комплекта скопированы в `F:/1C/Projects/v8-ci/build/release` с повторной проверкой хешей. CLI из исходного и скопированного комплекта выводит `v8-ci 0.1.21`.

Логи проверки и исполнения сохранены в `build/infobase-corruption-verification/` изолированной рабочей копии.
