# Формирование релиза в Docker

Сценарий формирует `.cf` из EDT-исходников
[Kyrales/otus_JenkinsExample_EDT, ветка `v8-ci`](https://github.com/Kyrales/otus_JenkinsExample_EDT/tree/v8-ci).
Он только создаёт локальные артефакты и не публикует Release, не создаёт тег и не изменяет версию.

## Требования

- репозитории `v8-ci` и `otus_JenkinsExample_EDT` клонированы рядом;
- собранный `v8-ci` доступен как `..\..\target\release\v8-ci.exe`;
- Docker image содержит совместимый `v8-runner`, платформу 1С, EDT CLI и seed
  `/opt/onec-ci/base-ib/1Cv8.1CD`;
- `CI_IMAGE` содержит имя этого image;
- `ONEC_HASP_SERVER` содержит адрес сервера лицензий.

## Запуск

```powershell
Set-Location examples\docker-release

..\..\target\release\v8-ci.exe `
  --config v8ci.yaml `
  --policy host-policy.yaml `
  validate

..\..\target\release\v8-ci.exe `
  --config v8ci.yaml `
  --policy host-policy.yaml `
  run release
```

`v8.prepare` собирает конфигурацию в подготовленной файловой базе, затем `v8.make.cf` выгружает
из неё файл поставки и соседний файл SHA-256. Для локального запуска из ветки файлы находятся в
`build/v8-ci/<run-id>/results/` клонированного проекта и называются
`otus_jenkinsexample_edt_snap.cf` и `otus_jenkinsexample_edt_snap.cf.sha256`.
