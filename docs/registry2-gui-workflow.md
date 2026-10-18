# Локальная сборка GUI и отправка на dockerman

GUI умеет собирать, получать, отправлять и применять образы. Registry — общий
registry2.kpkrs.ru на dockerman, доступ через NPM HTTPS и Local Network Only.
В каждом проекте используется отдельный repository; пример нового проекта:
registry2.kpkrs.ru/myproject-ci:0.1.0. Никакие команды ниже не создают проект,
CI-конфигурацию или GitLab runner registration автоматически.

## Новый проект

1. Откройте проект в build/release/windows/v8-ci_gui.exe.
2. Docker → Настроить сборку образа… → нужный способ, например
   «Из образов 1С и EDT». Укажите компоненты, seed, версии и локальный Docker
   context (обычно desktop-linux).
3. Registry: registry2.kpkrs.ru, Repository: myproject-ci, Tag:0.1.0.
   Сохраните. Запуск → Подготовка образа Docker → Собрать / пересобрать.
4. Один раз выполните вход в registry из PowerShell на ПК. Используйте тот же
   context, что в GUI; login спросит пароль интерактивно:

```powershell
docker --context desktop-linux login registry2.kpkrs.ru --username v8-ci
```

Учётные данные registry сохранены в ignored F:\1C\Projects\v8_ci_gitlab\.env,
REGISTRY_USER/REGISTRY_PASSWORD. Пароль не передавайте аргументом командной строки.
В GUI нажмите **«Отправить в registry»** в блоке «Подготовка образа Docker»
на вкладке «Запуск». Кнопка отправляет полное имя образа с явным registry и тегом
в выбранном Docker context. Ход отправки и ошибки доступны в «Журнал Docker»;
отправку можно отменить. Настройки CI после отправки не меняются автоматически.

Если образ собран с локальным именем, перед отправкой добавьте тег и выберите
это полное имя в GUI:

```powershell
docker --context desktop-linux tag myproject-ci:0.1.0 registry2.kpkrs.ru/myproject-ci:0.1.0
```

5. Получите image на dockerman. Пример полного вызова с текущим pinned SSH:

```powershell
& 'C:\Program Files\PuTTY\plink.exe' -batch -ssh -hostkey 'SHA256:DZdtGb22EYEQ/DWq7LVYvn+ptnZxGmRxezfhZqGaUVY' -i 'C:\Yandex.Disk\My_doc\ssh_dockerman.ppk' 'root@192.168.1.59' 'DOCKER_CONFIG=/srv/v8-ci/registry-client docker pull registry2.kpkrs.ru/myproject-ci:0.1.0'
```

6. В подготовленном CI нового проекта задайте
   V8_CI_IMAGE=registry2.kpkrs.ru/myproject-ci:0.1.0. Назначьте runner, подготовьте
   отдельные state/locks/infobase prefixes и secrets по инструкции настройки.
   До подключения второго проекта расширьте drain скриптов deploy/activation
   на все обслуживаемые проекты. Текущие scripts рассчитаны на v8_ci_gitlab.

Используйте новый тег для следующей сборки. Если переиспользуете текущий,
дождитесь завершения pipeline, опубликуйте и повторно получите image на dockerman.
Локальный «Использовать выбранный» в GUI не меняет переменную GitLab.

## Текущий v8_ci_gitlab

Собранный GUI базовый образ v8_ci_gitlab-ci:0.1.16 можно передать имеющимся helper.
Он экспортирует локальный base, переносит его на dockerman, собирает окончательный
CI image с актуальным v8-ci musl, проверяет, публикует и активирует тег после drain:

```powershell
cd F:\1C\Projects\v8_ci_gitlab
.\tools\ci\update-gitlab-ci-image.ps1 `
  -BaseImage v8_ci_gitlab-ci:0.1.16 `
  -TransferBaseImage `
  -ImageTag 0.1.16 `
  -Activate
```

Перед вызовом tracked изменения проекта должны быть закоммичены. Helper привязан
к этому проекту; использовать его для другого без адаптации нельзя.