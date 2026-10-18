# Общий stack v8-ci на dockerman

Для нового хоста см. [инструкцию развёртывания контура для ИИ](../../docs/ai-ci-contour-setup.md).
Она описывает первичную установку, переносимые параметры и обязательную очистку;
этот файл фиксирует устройство конкретного dockerman.

`compose.v8-ci.yml` содержит общий GitLab Runner и Docker Registry.
Проектный Allure разворачивается отдельной схемой в v8_ci_gitlab/tools/ci.
На сервере общая схема: /srv/v8-ci/deployment/compose.yaml (project v8-ci),
проектная: /srv/v8-ci-gitlab/deployment/compose.yaml (project v8-ci-gitlab).

После миграции 2026-10-18 существующие bind-каталоги /srv/v8-ci-gitlab сохранены,
чтобы не переносить registry layers, credentials и durable CI state.
Оба stack управляются независимо. Остановка Allure не останавливает runner/registry.
Общий registry доступен как registry2.kpkrs.ru через NPM HTTPS с Local Network Only.
Backend слушает 127.0.0.1:5051 и 192.168.1.59:5051 и требует логин/пароль.
Проекты используют отдельные repositories и именованные теги.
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

## NPM: настраивает пользователь вручную

- Domain Names: registry2.kpkrs.ru.
- Scheme: http; Forward IP:192.168.1.59; Forward Port:5051.
- Cache Assets и Websockets Support: выключены.
- Access List: Local Network Only с разрешением192.168.1.0/24 и запретом остальных адресов.
- SSL: отдельный действующий сертификат для registry2.kpkrs.ru, Force SSL включён.
- Advanced:

```nginx
client_max_body_size 0;
proxy_request_buffering off;
proxy_buffering off;
proxy_read_timeout 900s;
proxy_send_timeout 900s;
```

Логин проверяет сам registry; отдельная парольная авторизация NPM не требуется.
401 без credentials — ожидаемый ответ registry, 403 вне разрешённых сетей — NPM.
Существующий registry.kpkrs.ru на135 не меняется. Общая схема требует заранее
созданных /srv/v8-ci/registry-auth/htpasswd (bcrypt) и закрытого Docker config
в /srv/v8-ci/registry-client. В runner этот config монтируется read-only,
DOCKER_CONFIG указывает на /srv/v8-ci/registry-client. Учётные данные остаются
в ignored .env проекта и закрытых каталогах сервера; в репозиторий не включаются.
Текущий CI image: registry2.kpkrs.ru/v8_ci_gitlab-ci:0.1.16, без @sha256.
## Автоматическая очистка

После pipeline выполняется v8.cleanup (временные ИБ и резервирование).
Дополнительно v8-ci-state-retention.timer вызывает v8-ci clean --older-than 24h
--root-id primary в06:00 и18:00 MSK, как на145. Удаляются только завершённые
managed runs старше суток; активные и незавершённые пропускаются. Unit-файлы
лежат рядом с Compose, на сервере — в /etc/systemd/system. Первый запуск
2026-10-18: examined39, removed0, skipped39, failed0. Отключение расписания:
systemctl disable --now v8-ci-state-retention.timer.

Allure KEEP_HISTORY_LATEST=25; snapshot_retention=5. clean не удаляет Docker
images, BuildKit cache или registry manifests. На18.10.2026 диск165GB: занято18GB,
свободно139GB; registry3.6GB, Docker build cache4.8GB (423MB reclaimable).
Образы очищаются отдельно после смены активного image; глобальный docker system
prune и registry GC не запускаются расписанием, чтобы сохранить базы сборки
и rollback. Повторные pipeline не создают новые CI images: image строится
отдельным update-скриптом. При частых пересборках требуется отдельная политика
хранения image tags и registry garbage collection.
