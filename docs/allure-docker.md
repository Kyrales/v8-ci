# Allure Docker Service для v8-ci

Готовый [Compose-пример](../examples/allure/compose.yaml) поднимает два сервиса:
Allure API на порту `5050` и веб-интерфейс на `5252`. В примере используются API `frankescobar/allure-docker-service:2.44.0`, UI
`frankescobar/allure-docker-service-ui:7.0.0`, healthchecks, постоянное
хранилище проектов и история последних 25 отчётов. Пример подходит для GitLab,
GitFlic и локального запуска: публикацию выполняет шаг `report.publish`.

## Запуск

На узле с Docker Engine и Compose скопируйте каталог `examples/allure`
в отдельный каталог развёртывания и создайте `.env` из `.env.example`.
Значения по умолчанию рассчитаны на доступ с самого узла через loopback.

Пример локальных настроек (для удалённого доступа укажите адрес своего сервера):

```dotenv
COMPOSE_PROJECT_NAME=v8-ci-allure
ALLURE_BIND_ADDRESS=127.0.0.1
ALLURE_API_PORT=5050
ALLURE_UI_PORT=5252
ALLURE_PUBLIC_API_URL=http://127.0.0.1:5050
ALLURE_PROJECTS_PATH=allure-projects
```

Проверьте доступность портов и выполните в каталоге развёртывания следующие команды.

```bash
docker compose --env-file .env config --quiet
docker compose --env-file .env up -d
docker compose --env-file .env ps
curl --fail http://127.0.0.1:5050/allure-docker-service/version
curl --fail --output /dev/null http://127.0.0.1:5252/
```

Оба контейнера должны перейти в состояние `healthy`. При ошибке смотрите
`docker compose --env-file .env logs --tail 100 allure allure-ui`.
Для удалённого сервиса замените loopback на выбранный адрес API и UI.

`ALLURE_PUBLIC_API_URL` — адрес API, доступный **браузеру пользователя**:
UI обращается к нему из браузера. Имя Compose-сервиса `allure` здесь обычно
не подходит. При доступе через HTTPS-прокси задайте публичный HTTPS-адрес API.
Пример не включает авторизацию и предназначен для доверенной внутренней сети;
для внешнего доступа настройте контролируемый HTTPS-прокси.

## Подключение v8-ci

В `v8ci.yaml` добавьте или настройте блок:

```yaml
report:
  publish:
    allure:
      service_url: ${ALLURE_SERVICE_URL}
      project_id: ${ALLURE_PROJECT_ID}
      publish_mode: live
      request_timeout: 2m
```

Для узла выше `ALLURE_SERVICE_URL=http://127.0.0.1:5050/`.
Это корень API, без суффикса `/allure-docker-service`: адаптер добавляет его
сам. Адрес должен быть доступен процессу `v8-ci`; он может отличаться от
публичного адреса, используемого браузером.

Для `${ALLURE_SERVICE_URL}` и `${ALLURE_PROJECT_ID}` разрешите оба имени
в `allowed_env`. В CLI задайте их в окружении. Для проектов с независимой
историей используйте разные ID, даже если ветки называются одинаково.

В GUI явно заданный ID имеет приоритет. Если его нет, GUI формирует ID
по текущей ветке, например `feature/42` даёт `feature-42`. Вне Git и при
отдельно выбранном коммите используется `local`. GitLab и GitFlic используют
имя ветки или тега в формате slug.

v8-ci автоматически выбирает служебный каталог блокировок. На одном компьютере
публикации в один проект выполняются по очереди у одного пользователя, при прямом
SSH-запуске — в рамках одного каталога состояния сервера. Для публикации с разных
машин дождитесь завершения предыдущей отправки в тот же проект.
Подробности — в [конфигурации](configuration.md#интеграции).

Добавьте `report.publish` после тестовых шагов и до `notify.send`/`v8.cleanup`
в нужный pipeline. `CHECK_RESULTS_EVERY_SECONDS=NONE` отключает автоматическую
генерацию: отчёт создаёт `v8-ci` после загрузки результатов. Первая публикация
создаёт отсутствующий Allure project через API. После реального запуска
проверьте ссылку отчёта, результаты тестов, историю и статус `report.publish`.
Проверка healthcheck сама по себе загрузку тестовых результатов не проверяет.

## Хранение и остановка

Named volume `allure-projects` хранит проекты, отчёты и историю. Compose
добавляет к нему имя проекта, поэтому разные `COMPOSE_PROJECT_NAME` получают
разные volumes. Для GitLab используйте своё имя проекта и не монтируйте
хранилище другого проекта. Также можно задать абсолютный путь каталога вместо имени
volume через `ALLURE_PROJECTS_PATH`.

`docker compose --env-file .env down` останавливает сервисы с сохранением
named volume. Не добавляйте `--volumes`, если историю нужно сохранить.
Перед обновлением сохраните `.env`, `compose.yaml` и резервную копию
хранилища при остановленном сервисе; откат включает прежние образы и при
необходимости восстановление этой копии.

Первоисточники: [Allure Docker Service](https://github.com/fescobar/allure-docker-service)
и [Allure Docker Service UI](https://github.com/fescobar/allure-docker-service-ui).
