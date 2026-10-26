# SonarQube: фактическая приёмка 2026-10-26

## Развёртывание — проверено

Цель: dockerman, 192.168.1.59, `/srv/sonarqube`.
Пользователь явно подтвердил установку SonarQube/PostgreSQL/BSL,
смену admin-пароля и HTTP в доверенной LAN.

- Docker 29.8.1, Compose 5.5.1; до установки порт 9000 свободен,
  deployment и его Compose-тома отсутствовали.
- Образы закреплены digest в `examples/sonarqube/compose.yaml`.
- `sonarqube-db-1` и `sonarqube-sonarqube-1`: healthy.
- LAN `http://192.168.1.59:9000/api/system/status`:
  `version=26.2.0.119303`, `status=UP`.
- API installed plugins: `communitybsl=1.20.0`,
  `communityBranchPlugin=26.2.0`.
- BSL JAR проверен SHA256 до установки; bundled branch plugin сохранён.
- Свежие логи: Web Server operational, Compute Engine started,
  SonarQube operational.
- Начальный admin-пароль сменён; authenticated validate: `valid=true`.
  Пароль не печатался. Файлы `.env`, `.admin-password`, `.admin-curl.cfg`
  принадлежат root с правами 0600 в `/srv/sonarqube`.
- PostgreSQL не публикует порт на хосте; Sonar слушает LAN IP:9000.
- Соседние registry, runner и Allure продолжают работать.

Первый запрос смены пароля отклонён HTTP 400: генератор hex не выполнял
требования API к uppercase/lowercase/digit/special. После чтения описания
живого API генерация исправлена; `finish-dockerman-admin.sh` завершил
согласованную смену пароля. Лишний CR в конце PowerShell stdin дал exit127
после успешных действий; добавлен явный exit для будущих запусков.
Последующая отдельная проверка завершилась exit0 и подтвердила состояние.
Повторная установка и удаление томов не выполнялись.

## Приёмка анализа — выполняется

После отдельного явного подтверждения пакета Linux-проб создан приватный
проект `v8_ci_gitlab` (основная ветка `develop`) и project analysis token
со сроком до 2027-01-24. Значение токена не выводилось; файл находится
в закрытом каталоге `/srv/v8-ci-gitlab/work/sonar-acceptance-20261026`.
Закреплённый scanner image скачан с проверенным digest.

Первая проба остановилась до обращения к Docker: сокращённая конфигурация
`ci-linux --only-stage sonar.scan` сохраняла default `ci-local`, которого
уже не было в сокращённом наборе pipeline. Регрессионный тест воспроизвёл
`UnknownDefaultPipeline`, затем прошёл после исправления (`0ef83ae`),
вместе с остальными 70 проверками конфигурации. Успешный анализ этим
запуском не подтверждён. Перед повторением требуется новый релиз.

Повторный запуск `dd040042-4e86-4db9-b482-2fa07c7bb192` прошёл загрузку
конфигурации и остановился на проверке файлов до scanner. В закреплённом
образе отсутствуют `find` и `cmp`; фактический `sonar_scan.log` содержит
`command not found`. Auto повторил проверку через copy и тоже отказал.
`sonar-resources.json` подтверждает `cleanup=clean`. В `835baac` проверка
заменена на встроенный Python из того же scanner-образа: точный список
обычных файлов, запрет ссылок/специальных файлов, ошибки обхода и SHA-256.
Регрессионная проверка RED → GREEN, scanner suite 18/18; реальный повтор
остаётся необходимым после новой сборки.

Следуют реальные BSL/SCM пробы
через v8-ci: mount, forced copy, Windows → dockerman copy, timeout/cancel
и проверка очистки. Их нельзя считать проверенными по состоянию HTTP UP.

GitLab pipeline ещё не запускался; push не выполнялся. Аннотации реального
job, failed retry и параллельные pipeline остаются критериями приёмки.
MR-анализ также не проверен реальным MR.
