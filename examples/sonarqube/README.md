# SonarQube на dockerman

Deployment: `/srv/sonarqube`, адрес `http://192.168.1.59:9000`.
Версии образов и checksum BSL JAR закреплены в [versions.json](versions.json).
Матрица BSL поддерживает SonarQube 25.4+ / Java 21; реальную совместимость
проверяют анализом, одного запуска web недостаточно.

Перед установкой проверить память, диск, свободный порт 9000 и Linux limits
из versions.json. Лимиты Compose рассчитаны на хост с 16 GiB RAM;
scanner сначала запускать один, оставляя память registry/runner/Allure.

1. Подготовить отдельную папку и `.env` из `.env.example` с новым случайным
   паролем БД. Не переносить пароль локальной установки, не коммитить `.env`.
2. Проверить `docker compose config --quiet`, запустить PostgreSQL/SonarQube.
3. Загрузить BSL JAR по URL versions.json, сверить SHA256 до копирования.
   Остановить SonarQube, скопировать JAR в
   `/opt/sonarqube/extensions/plugins/`, выставить права чтения и запустить.
   Не заменять extensions пустым bind mount: это скрывает branch plugin.
4. Проверить Compose health, `/api/system/status` = UP, свежие логи и
   `/api/plugins/installed`: встроенный branch plugin и BSL нужных версий.
5. При первом входе сменить admin/admin, создать analysis token проекта;
   хранить его в SONAR_TOKEN (masked CI variable/окружение), не в properties.
6. Выполнить реальный BSL-анализ, проверить обработку server task, issues и SCM
   blame. Scanner успех означает отправку отчёта, не прохождение Quality Gate.

PostgreSQL не публикует порт. Данные сохраняются в named volumes.
Rollback нового deployment: `docker compose stop`, сохранив все тома.
Не выполнять `down -v` и не менять соседние Compose-проекты.
Перед обновлением существующего deployment необходим отдельный backup БД.

В этом примере нет scanner-сервиса: v8-ci запускает отдельный контейнер на
каждый анализ, используя pinned image из versions.json. Checkout монтируется
read-only при доступности Docker daemon; иначе передаётся snapshot файлов.

Команды выше описывают порядок работы. Перед изменениями удалённого сервера
оператор получает точные OpenSSH-команды с проверенным target/host key и
подтверждает конкретный план; этот README не является подтверждением.
