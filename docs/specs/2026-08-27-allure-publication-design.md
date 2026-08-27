# Публикация Allure средствами v8-ci

## Цель

Шаг `report.publish` v8-ci публикует результаты YAxUnit и Vanessa Automation
в Allure Docker Service. Полный форматированный JSON команды `v8-ci plan`
сохраняется; publication-узлы дополнительно показывают эффективный
`step.publish_mode`.

## Конфигурация и policy

```yaml
allure:
  service_url: ${ALLURE_SERVICE_URL}
  project_id: ${ALLURE_PROJECT_ID}
  publish_mode: live
  request_timeout: 2m
  locks:
    mode: shared
    root: ${ALLURE_LOCK_ROOT}
```

Policy используется только для разрешения environment и файловых ресурсов.
В `allowed_env` должны быть `ALLURE_SERVICE_URL`, `ALLURE_PROJECT_ID` и
`ALLURE_LOCK_ROOT`; последний также указывается в
`approved_shared_lock_roots`. Поля `trusted_endpoint_origins` и
`trusted_pipeline` не используются. `service_url` может быть HTTP или HTTPS;
проверяются только корректность URL, отсутствие credentials/fragment/query и
сохранение configured origin при запросах.

`ALLURE_PROJECT_ID` должен быть детерминированным идентификатором проекта.
Обёртка GitFlic формирует его из имени ветки: например,
`feature/21_component_ci` → `feature-21-component-ci`.

## Allure Docker Service API

Live-публикация под общей блокировкой выполняет `GET projects`, при отсутствии
проекта — `POST projects`, затем `GET clean-results`, multipart
`POST send-results?project_id=...&force_project_creation=true` с полями `files[]`
и пакетной/потоковой передачей файлов, после чего `GET generate-report` и
извлекает непустой `.data.report_url`. Redirect и уход на другой origin
запрещены.

Результат и лог:

```text
Report publication: published; project=feature-21-component-ci; url=...
```

`disabled` и `dry-run` не выполняют HTTP-запросов. Отсутствие узла
`report.publish` означает отсутствие публикации.

## Миграция

Отдельная GitFlic-job публикации сохраняется до подтверждения реального
pipeline с новой версией v8-ci. После подтверждения она удаляется, а метрики,
уведомления и диагностика переходят на результат `report.publish`. Откат —
возврат `publish_mode: disabled` и старой job.

