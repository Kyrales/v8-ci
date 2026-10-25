# Тесты серверной базы в Docker

Сценарий запускает YAxUnit и Vanessa Automation для
[Kyrales/otus_JenkinsExample_EDT, ветка `v8-ci`](https://github.com/Kyrales/otus_JenkinsExample_EDT/tree/v8-ci)
на сервере 1С и PostgreSQL.

## Требования

- репозитории `v8-ci` и `otus_JenkinsExample_EDT` клонированы рядом;
- собранный `v8-ci` доступен как `..\..\target\release\v8-ci.exe`;
- Docker image содержит совместимый `v8-runner`, платформу 1С, EDT CLI и seed
  `/opt/onec-ci/base-ib/base.dt`;
- сервер 1С и PostgreSQL доступны из Docker-контейнера;
- заданы переменные `CI_IMAGE`, `SERVER_1C`, `SERVER_USER_1C`, `SERVER_PASSWORD_1C`,
  `SERVER_PG`, `SERVER_USER_PG` и `SERVER_PASSWORD_PG`.

Учётным данным PostgreSQL нужны права создавать и удалять базы. Имена трёх временных баз заданы
в секции `databases`; измените их, если несколько проектов используют один кластер.

## Запуск

```powershell
Set-Location examples\docker-server-tests

..\..\target\release\v8-ci.exe `
  --config v8ci.yaml `
  --policy host-policy.yaml `
  validate

..\..\target\release\v8-ci.exe `
  --config v8ci.yaml `
  --policy host-policy.yaml `
  run tests
```

Pipeline создаёт отдельные серверные базы для подготовки, YAxUnit и Vanessa Automation. Локальная
блокировка не позволяет двум запускам одновременно использовать одинаковые имена баз; cleanup
удаляет временные базы после выполнения.

Для syntax назначена отдельная база databases.syntax. Конвейер запускает syntax параллельно цепочке YAxUnit → VA после подготовки. Для одновременного запуска всех проверок замените у VA needs на [v8.prepare]. Общий лимит задаёт scheduling.max_parallel. Временные базы этапов должны иметь уникальные имена.
