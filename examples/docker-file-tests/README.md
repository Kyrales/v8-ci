# Тесты файловой базы в Docker

Сценарий запускает YAxUnit и Vanessa Automation для
[Kyrales/otus_JenkinsExample_EDT, ветка `v8-ci`](https://github.com/Kyrales/otus_JenkinsExample_EDT/tree/v8-ci)
в файловом режиме. Его `v8project.yaml` уже описывает EDT-конфигурацию, расширение YAxUnit и
профиль Vanessa Automation.

## Требования

- репозитории `v8-ci` и `otus_JenkinsExample_EDT` клонированы рядом;
- собранный `v8-ci` доступен как `..\..\target\release\v8-ci.exe`;
- Docker image содержит совместимый `v8-runner`, платформу 1С, EDT CLI и seed
  `/opt/onec-ci/base-ib/1Cv8.1CD`;
- `CI_IMAGE` содержит имя этого image;
- `ONEC_HASP_SERVER` содержит адрес сервера лицензий.

## Запуск

```powershell
Set-Location examples\docker-file-tests

..\..\target\release\v8-ci.exe `
  --config v8ci.yaml `
  --policy host-policy.yaml `
  validate

..\..\target\release\v8-ci.exe `
  --config v8ci.yaml `
  --policy host-policy.yaml `
  run tests
```

Pipeline подготавливает временную файловую базу из seed, загружает EDT-исходники, выполняет оба
набора тестов и удаляет временные ресурсы. При сбое тестовые артефакты сохраняются в каталоге
запуска под `build/v8-ci` клонированного проекта.

Конвейер запускает syntax параллельно цепочке YAxUnit → VA после подготовки. Для одновременного запуска всех проверок замените у VA needs на [v8.prepare]. Общий лимит задаёт scheduling.max_parallel. Файл исключений можно подключить через syntax.exception_file; путь отсчитывается от этого v8ci.yaml.
