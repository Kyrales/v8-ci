# Контракт синтаксической проверки runner

Проверено 2026-10-24: v8-runner **0.11.2**, собранный без изменения исходников
из `v8-runner-rust` SHA `f8370b6ef2eba3f3af29871e0ab45a1058652616`.
В PATH находился старый 0.5.5; он не использовался для проверки контракта.
Минимальная версия v8-ci для остальных команд остаётся 0.11.2.

Для проверки создана отдельная файловая база в служебном каталоге этой задачи
через `v8-runner infobase create`. Базы соседних проектов не использовались.
Платформа: Windows 1С 8.5.1.1522. Проверены команды:

```text
v8-runner --config <private>/v8project.yaml --json-message syntax --thin-client --server --unreference-procedures --handlers-existence --empty-handlers --extended-modules-check
```

`syntax` — алиас `check`; JSON содержит `command: check`. Отдельная подкоманда
не нужна: проверку Конфигуратором определяет `format: DESIGNER` служебного проекта.
`--exception-file` у runner относится к EDT; исключения Конфигуратора обрабатывает v8-ci.

| Реальный сценарий | Exit CLI | data.status | data.exit_code | Итог адаптера |
| --- | --- | --- | --- | --- |
| Пустая конфигурация | 0 | clean | 0 | Succeeded |
| UnknownProcedure в модуле управляемого приложения, загруженном через push | 3 | issues_found | 101 | TestFailed |
| Отсутствующая выделенная файловая база | 3 | tool_failed | 1 | InfraFailed |

Обезличенные ответы этих запусков сохранены в `tests/fixtures/runner/syntax-*.json`.
В последнем случае runner также выдаёт issue severity ERROR; это **техническая**
ошибка, которую нельзя превратить в успех фильтром исключений.

Структура: `data.status`, `exit_code`, `check_name: designer-config`, `issues`,
`summary: {errors,warnings,info}`, `duration_ms`, `platform_log_path`; текущая сборка
также выдаёт `provider` и `provider_dispatched`. Отсутствие последнего поля в раннем
контракте не равнозначно false. Явное false, preview/planned и log_read_warning не
доказывают выполненную проверку. Числа summary должны совпадать с issues.

JSON issue содержит object/path, line/column, message, severity. Реальный `/Out`
дополнительно содержит строку исходного текста с `<<?>>` и контекст проверки;
для полной совместимости исключений адаптер этапа должен восстановить продолжения
из безопасно прочитанного журнала внутри attempt и сверить их с JSON. Одной
реконструкции заголовка issue для этого недостаточно.

Оригиналы запусков и журналы находятся в git-ignored каталоге
`.superpowers/sdd/2026-10-24-syntax-and-pipeline-needs/probe/`.
Реальный pipeline v8-ci, Docker/server-выполнение и Allure этим probe ещё не проверены.
