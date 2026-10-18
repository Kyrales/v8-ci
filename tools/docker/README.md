# Общий stack v8-ci на dockerhost

`compose.v8-ci.yml` содержит общий GitLab Runner и Docker Registry.
Проектный Allure разворачивается отдельной схемой в v8_ci_gitlab/tools/ci.
На сервере общая схема: /srv/v8-ci/deployment/compose.yaml (project v8-ci),
проектная: /srv/v8-ci-gitlab/deployment/compose.yaml (project v8-ci-gitlab).

После миграции 2026-10-18 существующие bind-каталоги /srv/v8-ci-gitlab сохранены,
чтобы не переносить registry layers, credentials и durable CI state.
Оба stack управляются независимо. Остановка Allure не останавливает runner/registry.
Общий registry остаётся 127.0.0.1:5051, доступен всем CI-проектам этого Docker daemon;
проекты должны использовать отдельные имена image repositories и закреплять digest.
CF и checksum хранятся в GitLab Package Registry, а не в этом Docker Registry.

Контейнер runner общий по размещению, но регистрация ID1 пока project-scoped.
Подключение других проектов требует назначения runner в GitLab либо добавления
отдельной group/project registration в постоянный config.toml. Не заменяйте
существующую регистрацию или runner_instance_id действующего проекта.
Текущие deploy/image activation scripts проверяют pipeline проекта otus/v8_ci_gitlab;
перед включением других регистраций необходимо расширить drain на все обслуживаемые
проекты. До этого многопроектное обслуживание не считается настроенным.
