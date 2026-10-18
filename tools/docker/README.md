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

Migration evidence (2026-10-18): shared stack v8-ci deployed at
/srv/v8-ci/deployment/compose.yaml; old stack retains Allure only. Backup:
/srv/v8-ci/backups/stack-split-20261018 (includes runner config; root-only).
Allure container start times were checked unchanged. Registry returned its
v8_ci_gitlab-ci repository and active digest66a3af8... remained installed.
Deploy helper live check succeeded against v8-ci-runner-1 without restarting it.

If reverting the stack split, first pause/drain the runner. Restore the old
runner image tag v8-ci-gitlab-runner:18.5.0 from v8-ci-runner:18.5.0 (same image),
stop/remove only the new shared runner/registry containers without deleting data,
restore the backed-up combined Compose and start its runner/registry. Allure
and bind storage remain unchanged. Restore the matching deploy helper runner
name when reverting. Registry history was retained; five obsolete local CI images
were removed by exact references, keeping the active CI image and rebuild base.
