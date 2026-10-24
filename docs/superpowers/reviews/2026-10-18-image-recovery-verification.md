# Проверка сборки и обновления Docker image

Дата: 2026-10-18. Код исправления: `dde9036`.

## Причины и изменения

- Первоначальный отказ: BuildKit не получил token с auth.docker.io для builder
  `rust:1.95-slim-bookworm`. Повторный pull успешно прошёл; постоянная причина
  сетевого отказа не установлена, настройки сети не изменялись.
- Терминальная ошибка прямой сборки ошибочно оставляла Unknown и блокировки.
  Теперь Failed разрешён только при подтверждённом terminal solver error,
  полном выводе, завершении клиента, неизменном доступном context и отсутствии
  признаков отмены/обрыва транспорта. Для компонентной сборки кандидат должен
  отсутствовать. Неопределённые случаи продолжают сохранять Unknown.
- Закрытие окна с неизвестной неуправляемой операцией разрешено с подтверждением;
  реестр и резервирования сохраняются. Работающие процессы не уничтожаются.
- Повторное использование Windows PID могло блокировать следующий этап даже
  после наблюдённого завершения предыдущего. Этап освобождает процессную
  идентичность по завершённому CliInvocation с точным совпадением идентичности.

## Проверки

- GUI suite: 624/624; `build/acceptance/tests/image-recovery-final.trx`.
  После финального уточнения direct-build completion отдельно 18/18:
  `build/acceptance/gui-last-fix.log`.
- Детерминированные регрессии: terminal error, daemon unavailable, EOF,
  внешняя отмена/таймаут, потеря строк вывода, wrapper failure, закрытие окна,
  сохранение реестра, идентичность процесса и очистка компонентного контекста.
- Реальная компонентная сборка через DockerViewModel: успешно; повторное
  открытие настроек и runtime/entrypoint проверены. Отчёт:
  `build/acceptance/components/ready-dt-20261018-172653.json`.
- Реальная отправка существующего base через DockerViewModel.PushAsync: 1/1,
  `build/acceptance/gui-real-push.log`. Рабочее окружение при push не изменяется.
- Базовый image: `registry2.kpkrs.ru/v8_ci_gitlab-base:0.1.16`,
  ID `sha256:e7d781f81efc2e0e686354fe5ed7e40c2ede9326c80ef21d636b65c5cb70a3f0`.
- SHA-256 DT в контейнере совпадает с исходным:
  `E3C540FC4920C118727E1B18EA4980BD79E82197C5FB292A2468CB08E4298D19`.
- Обновление dockerman: свежий pull base, сборка кандидата, smoke, push,
  drain и активация завершены. Итоговый CI image:
  `registry2.kpkrs.ru/v8_ci_gitlab-ci:0.1.16`,
  ID `sha256:d1b5cb47c3090c1c0d62fd2cc9690f910a15e13389b9228f68ba7e8ee7e230ff`.
  Лог: `build/acceptance/dockerman-image-update.log`.
- [GitLab pipeline 26](https://gitlab.kpkrs.ru/otus/v8_ci_gitlab/-/pipelines/26):
  success. YAxUnit 99/99, Vanessa 2/2 в каждой из двух групп; report, release,
  notify и cleanup success. Артефакты: `build/acceptance/pipeline26-handoff.zip`.
- После pipeline временных CI-контейнеров нет. Registry и Allure healthy;
  runner работает. Таймер `v8-ci-state-retention.timer` запланирован на 06:00.
- Стандартный `build-release.ps1` завершён с кодом 0 после последних исправлений.
  Проверены четыре бинарника, SHA-256 и содержимое `build/release/v8_ci_v0_1_16.zip`.
  Packaging tests 4/4; журнал сборки `build/acceptance/verified-release.log`.
- Независимое sol high ревью `b9118ca..dde9036`: PASS, блокеров нет.

## Границы проверки

Операции GUI вызваны через реальные ViewModel и Docker Desktop; интерактивный
клик мышью не воспроизводился. Закрытие окна проверено WPF-тестом. Успех pipeline
относится к remote develop `63ce885ee024f629d7011ddb1e3cda7775a08ed0` и образу выше.
Коммиты helper `95308f0`/`903cad7` локальные; git push не выполнялся.
Существующие исторические Unknown не снимаются автоматически.
Настройка snapshot_retention=1 также пока локальна (`3dd8b90`); remote develop
в проверенном pipeline сохраняет пять snapshot-релизов. Проверка обновления
образа не означает публикацию локальных коммитов проекта.
