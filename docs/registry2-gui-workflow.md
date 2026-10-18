# Локальная сборка GUI и отправка на dockerhost

GUI умеет собирать, получать, отправлять и применять образы. Registry — общий
registry2.kpkrs.ru на dockerhost, доступ через NPM HTTPS и Local Network Only.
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

Учётные данные registry сохранены в ignored C:\Projects\v8_ci_gitlab\.env,
REGISTRY_USER/REGISTRY_PASSWORD. Пароль не передавайте аргументом командной строки.
В GUI нажмите **«Отправить в registry»** в блоке «Подготовка образа Docker»
на вкладке «Запуск». Кнопка отправляет полное имя образа с явным registry и тегом
в выбранном Docker context. Ход отправки и ошибки доступны в «Журнал Docker»;
отправку можно отменить. Настройки CI после отправки не меняются автоматически.
После просмотра сохранённого результата завершённой сборки кнопки следующих
операций остаются в этом же блоке. Неизвестный результат сначала требует проверки
и разрешения блокировки в списке операций.

Если образ собран с локальным именем, перед отправкой добавьте тег и выберите
это полное имя в GUI:

```powershell
docker --context desktop-linux tag myproject-ci:0.1.0 registry2.kpkrs.ru/myproject-ci:0.1.0
```

5. Получите image на dockerhost. Пример полного вызова с текущим pinned SSH:

```powershell
& 'C:\Program Files\PuTTY\plink.exe' -batch -ssh -hostkey 'SHA256:DZdtGb22EYEQ/DWq7LVYvn+ptnZxGmRxezfhZqGaUVY' -i 'C:\Yandex.Disk\My_doc\ssh_dockerhost.ppk' 'root@192.0.2.59' 'DOCKER_CONFIG=/srv/v8-ci/registry-client docker pull registry2.kpkrs.ru/myproject-ci:0.1.0'
```

6. В подготовленном CI нового проекта задайте
   V8_CI_IMAGE=registry2.kpkrs.ru/myproject-ci:0.1.0. Назначьте runner, подготовьте
   отдельные state/locks/infobase prefixes и secrets по инструкции настройки.
   До подключения второго проекта расширьте drain скриптов deploy/activation
   на все обслуживаемые проекты. Текущие scripts рассчитаны на v8_ci_gitlab.

Используйте новый тег для следующей сборки. Если переиспользуете текущий,
дождитесь завершения pipeline, опубликуйте и повторно получите image на dockerhost.
Локальный «Использовать выбранный» в GUI не меняет переменную GitLab.

## Текущий v8_ci_gitlab

Для GUI используйте базовый образ `registry2.kpkrs.ru/v8_ci_gitlab-base:0.1.16`,
переменную `V8_CI_BASE_IMAGE` и выключенное «Использовать после успеха».
Рабочая переменная `V8_CI_IMAGE` продолжает указывать на окончательный `-ci` image.
Базовый образ не должен заменять его через GUI build/push.

После успешной сборки нажмите «Отправить в registry». Затем выполните helper:
он получает свежий base из registry на dockerhost, собирает окончательный CI image
с актуальным v8-ci musl, проверяет, публикует и активирует тег после drain:

```powershell
cd C:\Projects\v8_ci_gitlab
.\tools\ci\update-gitlab-ci-image.ps1 `
  -BaseImage registry2.kpkrs.ru/v8_ci_gitlab-base:0.1.16 `
  -ImageTag 0.1.16 `
  -Activate
```

Перед вызовом tracked изменения проекта должны быть закоммичены. Helper привязан
к этому проекту; использовать его для другого без адаптации нельзя.
Получение base и сборка выполняются до переключения рабочего тега; при ошибке
этого этапа прежний CI image остаётся активным. Перезапуск runner/registry не нужен.
Если прежний CI image удалён из локального кэша Docker, helper сначала получает
его из registry для резервной копии. Пустой кэш не должен ломать повторное обновление.
После обновления проверьте оба тега в Images dockerhost и `paused=false` у Runner.
Кнопка «Получить / обновить из registry» работает в выбранном GUI Docker context;
при `desktop-linux` она обновляет образ на ПК, а не на dockerhost.

Если Docker Hub отказал на получении builder image (`auth.docker.io`), сохраните
полную ошибку из журнала и проверьте получение указанного в ней образа в том же
context. Успешный pull — проверка связи, после него требуется повторная сборка.
При неизвестном результате проверьте Docker и реестр операций. Закрытие GUI
с подтверждением сохраняет запись операции; само по себе оно не отменяет сборку
на стороне Docker.
