# v8-ci

<!-- markdownlint-disable-next-line MD033 -->
<img src="assets/v8_logo.jpg" alt="v8-ci" width="180">

`v8-ci` — оркестратор CI для проектов 1С на Rust. Работает под Windows/Linux и заменяет набор хрупких shell-скриптов, поведение которых зависит от конкретного агента.

Что умеет `v8-ci`:

- работает с исходниками конфигурации в формате Конфигуратора (XML) и EDT;
- описывает конвейер декларативно в типизированном YAML;
- содержит готовые шаги для запуска тестов YAxUnit и Vanessa Automation;
- собирает и публикует отчёты Allure по результатам тестирования;
- собирает файл поставки `.cf` и позволяет использовать его для формирования релиза;
- проверяет конфигурацию и права доступа до запуска 1С и внешних инструментов;
- одинаково работает с файловыми и серверными информационными базами, локально или в Docker;
- управляет временными базами, блокировками, отменой и очисткой после сбоев;
- сохраняет план, состояние и артефакты запуска для диагностики и восстановления;
- ограничивает доступ проекта к переменным окружения, файловой системе и публикациям политикой
  хоста.

В результате один и тот же конвейер воспроизводимо работает на рабочей станции и CI-агенте, а
инфраструктурные правила задаются отдельно от конфигурации проекта.

```text
v8-ci --config v8ci.yaml --policy host-policy.yaml validate
v8-ci --config v8ci.yaml --policy host-policy.yaml plan ci
v8-ci --config v8ci.yaml --policy host-policy.yaml run ci
v8-ci --policy host-policy.yaml clean --dry-run
```

Команда `clean` удаляет завершённые запуски старше суток, а из managed state — также брошенные
запуски без активного lease и незавершённого server session barrier. Перед удалением можно
посмотреть список через `--dry-run`; срок задаётся `--older-than`, а область — `--root-id`.

Schema v2 также поддерживает staged-запуск без привязки ядра к GitFlic/GitLab.
Первая job создаёт managed run. Следующие job продолжают его на том же
физическом runner по одноразовому bounded handoff:

```text
v8-ci run ci-develop --through v8.test.va --context context.json --handoff-out /srv/gitflic-runner/exports/v8-ci/412-v8-ci
v8-ci continue --handoff handoff-v8-ci --context context.json --through report.publish --handoff-out /srv/gitflic-runner/exports/v8-ci/412-report
v8-ci continue --context context.json --through v8.cleanup
```

Обычный локальный запуск остаётся одним процессом: `v8-ci run ci-develop --profile file`.

Для первого файла конфигурации скопируйте
[v8ci.example.yaml](v8ci.example.yaml). Если не задать `--policy` или
`V8_CI_POLICY`, действует политика default deny: переменные окружения,
монтирования, общие блокировки и live-публикации по умолчанию запрещены.

## Документация

- [Начало работы](docs/getting-started.md) — установка, первый файловый запуск и коды выхода.
- [Конфигурация](docs/configuration.md) — YAML, профили, шаги, политика и интеграции.
- [Эксплуатация](docs/operations.md) — состояние запуска, артефакты, отмена и диагностика.
- [Безопасность](docs/security.md) — границы доверия, секреты, пути и внешние сервисы.
- [Разработка](docs/development.md) — устройство репозитория, тесты и выпуск.
- [Архитектурный обзор](docs/architecture.md) — компоненты и поток выполнения.
- [Приложение для Windows](docs/windows-gui.md) — настройки проекта, запуск,
  Docker, журнал и история через отдельный `v8-ci_gui.exe`.
- [Машинный интерфейс GUI](docs/gui-cli-protocol.md) — события, адресная отмена,
  staged preflight, Docker identity и JSON-очистка. Минимальная версия CLI — 0.1.14.

## Референсы

- [v8-runner-rust](https://github.com/alkoleft/v8-runner-rust) — основа контракта с
  платформой 1С: `v8-ci` запускает его как внешний процесс и использует публичный
  типизированный JSON-ответ.

- [JenkinsLib](https://github.com/Kyrales/jenkins-lib) — источник проверенных CI-паттернов
  подготовки информационных баз: миграции БСП, проверки результата подготовки и создания
  независимых копий баз перед тестами. Эти паттерны реализованы средствами `v8-ci` на Rust.

## Лицензия

Проект распространяется по лицензии [MIT](https://spdx.org/licenses/MIT.html).
