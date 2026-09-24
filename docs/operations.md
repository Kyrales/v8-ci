# Эксплуатация

## Каталог запуска

Каждый `run` создаёт `build/v8-ci/<run-id>` рядом с конфигурацией:

```text
build/v8-ci/<run-id>/
├── run.json
├── v8_prepare.log
├── v8_test_yaxunit.log
├── v8_test_va.log
├── plan.json
├── prepared/
├── steps/
├── results/
│   └── summary.json
└── diagnostics/
```

`run.json` — машинный журнал жизненного цикла, шагов, попыток и очистки. `plan.json` — снимок DAG.
Файлы `<step_id>.log` в корне — основной человекочитаемый трейс этапов. Точки в ID
заменяются подчёркиваниями; будущие шаги регистрируются из плана автоматически.
В начале файла один раз указываются полный ID запуска, этап и часовой пояс.
В одном файле остаются все попытки этапа, команды, непустые stdout/stderr, время
`Europe/Moscow`, удобные для чтения длительности и итог. Полная команда дочернего
процесса выводится отдельной строкой `[КОМАНДА]`, а результат тестового этапа —
краткой строкой `[ТЕСТЫ]`. Запись идёт с буферизацией и сбрасывается не реже раза
в секунду и на границах операций.
Известные текстовые файлы внешних инструментов (логи platform, EDT и MCP) после
операции дописываются в тот же файл между читаемыми маркерами
`[ЛОГ-ФАЙЛ] Начало: <путь>` и `[ЛОГ-ФАЙЛ] Конец: <путь>`. Пустые внутренние секции
`stdout:` и `stderr:` в небольших platform-логах не выводятся. Технические identity,
диапазоны и хеши импорта не засоряют лог: checkpoint незавершённого импорта хранится
в `run.json` и используется для безопасного восстановления после сбоя.
`steps/` хранит данные шагов, `results/` — итоги и dry-run evidence, `diagnostics/` —
ограниченную диагностику. Часть каталогов появляется только при нужном шаге или ошибке.
Не редактируйте `run.json` вручную.

Telegram получает только эти завершённые root-логи в плоских ZIP-архивах, без
`run.json`, `steps/`, результатов и базы. Размер одной части ограничен 45 MiB;
слишком большой одиночный лог делится только в транспортной копии. В одном запросе
отправляется не более 10 документов, а подтверждённые batch фиксируются в state.

## Состояния, повторы и отмена

Шаг проходит pending, ready, running и terminal-состояние: succeeded, test-failed, infra-failed,
cancelled или skipped. Падение теста отличается от недоступного runner, Docker, сети или
повреждённого результата. Коды выхода описаны [здесь](getting-started.md#коды-выхода).

`retry` возможен только у тестов. Новая попытка не стартует, пока предыдущая не остановлена.
Автоматического повтора произвольных команд и публикаций нет.

Публичный CLI использует последовательный store-aware scheduler: один production executor
хранит подготовленную базу, материализованные тестовые базы, артефакты и номера попыток и
безопасно обновляет `run.json`. Общий scheduler отдельно поддерживает `max_parallel > 1` для
независимых stateless/fake исполнителей; это API не означает параллельный production run CLI.

Ctrl-C, Ctrl-Break (Windows) и SIGTERM (Unix) передают отмену дочерним процессам и контейнерам;
код выхода — `130`. После создания run root оркестратор старается записать terminal-состояние и
очистить зарегистрированные базы.

## Очистка, хранение и восстановление

По умолчанию удаляются только зарегистрированные payload баз внутри run root. Логи, состояние
и результаты остаются. Ошибка очистки превращает успех в инфраструктурную ошибку и записывается
в `run.json`.

`--keep-failed-infobase` сохраняет базу только при неуспехе. Она может содержать чувствительные
данные: ограничьте доступ и удалите её после анализа. Для удаления старой истории используйте
административную команду:

```text
v8-ci --config ./v8ci.yaml clean --dry-run
v8-ci --policy /etc/v8-ci/policy.yaml clean
v8-ci --policy /etc/v8-ci/policy.yaml clean --dry-run
v8-ci --policy /etc/v8-ci/policy.yaml clean --older-than 48h --root-id gitflic-linux-state
```

По умолчанию `clean` удаляет завершённые non-retained run старше 24 часов как из managed state,
так и из локального `build/v8-ci` рядом с переданным `--config`. Для локального запуска policy не
обязателен; `--root-id` по-прежнему ограничивает команду только именованным managed root.
Команда освобождает индексы и пустые служебные каталоги и показывает логические размеры удалённых
данных в итоговой строке. В managed state она также удаляет `running` и `cleanup-pending` старше
заданного срока, если их lease не занят. Активные, retained-run и записи с незавершённым
server session barrier пропускаются.
Сначала используйте `--dry-run`; systemd может вызывать ту же команду по расписанию.

Шаг `v8.cleanup` после очистки текущего запуска выполняет такой же sweep managed state со сроком
24 часа. Запуски прежних версий `v8-ci` удаляются без сравнения версии и SHA-256 бинарника;
занятый lease по-прежнему защищает живой процесс.

## Серверные блокировки и dirty marker

Роли `prepare`, `yaxunit`, `va` используют разные Ref и блокировки. `shared` root должен быть в
`approved_shared_lock_roots`; `local` годится только при одном хосте конкурентов.

Прерванный restore оставляет dirty marker. Следующий владелец должен успешно восстановить базу,
после чего marker снимается. Не удаляйте его вручную. Если процесс был жёстко завершён во время
session barrier, сначала проверьте `sessions-deny` через RAC. Не подбирайте `/UC` и не меняйте
боевую базу вручную: используйте только назначенный тестовый Ref и штатный повтор под lock.

## Чек-лист диагностики

1. Зафиксируйте код выхода и stderr.
2. Откройте последний `build/v8-ci/<run-id>`.
3. Проверьте lifecycle, шаг и cleanup в `run.json`, затем `plan.json` и `results/summary.json`.
   Там сохраняются версия `v8-ci`, profile, duration, attempt history и structured errors/warnings.
   Typed publication outcomes находятся в `results/publications/*/result.json`: даже отсутствующий
   adapter сохраняет `Disabled`. Результаты и evidence публикации проходят через `RunStore` и
   зарегистрированы с SHA-256 в artifact journal; notification использует persisted states и bounded
   `run.json` attachment. Ошибки содержат redacted code/message по фазе, а каждая неуспешная попытка —
   собственную typed reason, поэтому retry можно восстановить без чтения stdout/stderr.
   Для non-runner failures ищите коды `test.provider`, `test.effective-config`,
   `test.artifact` и `retry.quiescence`; их сообщения проходят общий redaction.
   Prepare, exec, make-CF и обязательная публикация аналогично сохраняют фазовые коды
   (`prepare.*`, `exec.failed`, `make-cf.*`, `publication.required`).
   Для опубликованного Allure-отчёта проверьте
   `results/publications/report.publish/report.html` и одноимённую запись с SHA-256 в
   `run.json`. В `result.json` поле `emailable.state` равно `available` и содержит только
   artifact path. Состояние `unavailable` допустимо и объясняется одной из bounded-причин:
   `http-status`, `content-type`, `empty`, `oversized`, `cancelled`, `deadline`. Path при
   `unavailable` отсутствует; заявленный path без зарегистрированного файла означает
   инфраструктурное повреждение, а не best-effort отказ сервиса.
4. Повторите `validate` и `plan` с теми же profile/pipeline.
5. Проверьте пути `V8_CI_RUNNER`/`V8_CI_DOCKER`, seed и разрешения policy.
6. Для Docker проверьте daemon, digest image и mount roots. Для EDT profile дополнительно
   выполните `1cedtcli --help` внутри image: executable без JRE/JDK завершается до build. Для
   клиентских тестов проверьте Xvfb/`DISPLAY` и источник лицензии: `ONEC_HASP_SERVER` либо
   разрешённый read-only mount лицензий/NETHASP.
7. Для HTTP проверьте HTTP/HTTPS base URL без credentials, query и fragment, режим и policy,
   не выводя секреты.
8. При dirty серверной базе привлеките владельца контура, не обходите lock.
9. Для server Vanessa проверьте два уровня `/UseHwLicenses-`: raw key TestManager и private-копию
   VAParams для TestClient. Исходный VAParams должен остаться неизменным.
10. Для любой Vanessa проверьте `steps/<va-id>/attempt-N/artifacts`: там должны быть top-level
    Allure files, зарегистрированные в `run.json`. Успешная попытка не должна оставлять
    `steps/<va-id>/attempt-N/private`; отсутствие Allure output классифицируется как
    `test.artifact`.

Для сравнения release artifacts не требуйте равенства бинарных CF без проверки содержимого:
внутренние `configVersion` могут отличаться при сборке из чистой и seed-базы. Загрузите обе CF в
отдельные временные ИБ, выполните
`ibcmd infobase config export --data=<data> --db-path=<ib> <output-directory>` и сравните
относительные пути и SHA-256 файлов. `ConfigDumpInfo.xml` оценивайте отдельно как служебный индекс;
metadata, modules, forms и binary payloads должны совпасть.

К отчёту об ошибке приложите нужные корневые логи этапов и версии
`v8-ci`/`v8-runner`.

## Staged CI и ручная очистка

Continuation jobs используют тот же managed run и одноразовые поколения handoff. Prepared-база
никогда не передаётся CI artifacts: jobs должны выполняться на одном runner. Потеря state,
другой `runner_instance_id`, повтор поколения или неоднозначный run завершаются fail closed.

`cleanup.enabled: false` переводит run в `terminal-retained`; следующий invocation не очистит
его автоматически. После диагностики владелец запуска выполняет точную административную команду:

```text
v8-ci cleanup --run-id 018f0f75-8f2c-7c54-9b0e-7c4e3d0d4581 --root-id gitflic-linux-state
```

Без `--root-id` допустим только один однозначный найденный run. Активный lease, неизвестный root,
сырой путь или несколько совпадений отклоняются. Очистка удаляет только зарегистрированные базы;
report, CF, release archive и диагностика остаются.

Native cumulative коды: `0` — успех, `1` — test failure, `2` — contract/config, `3` — infra,
`130` — cancel. Только CI-адаптер проекта может осознанно преобразовать промежуточный test-only
`1` для продолжения; stored native outcome не меняется.
