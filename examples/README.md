# Примеры запуска в Docker

Примеры основаны на проекте
[Kyrales/otus_JenkinsExample_EDT, ветка `v8-ci`](https://github.com/Kyrales/otus_JenkinsExample_EDT/tree/v8-ci).
Клонируйте его рядом с каталогом `v8-ci`:

```powershell
Set-Location ..
git clone --branch v8-ci https://github.com/Kyrales/otus_JenkinsExample_EDT.git
```

После этого выберите сценарий:

- [`docker-file-tests`](docker-file-tests/) — тесты файловой базы;
- [`docker-server-tests`](docker-server-tests/) — тесты серверной базы;
- [`docker-release`](docker-release/) — формирование `.cf`.

Каждый сценарий использует `v8project.yaml` непосредственно из клонированного проекта. Поэтому
состав конфигурации, расширений и тестов остаётся единым с проектом-образцом.
