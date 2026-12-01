# Подготовка системных компонентов автономной сборки

Это инструмент разработчика/выпуска. **GUI не запускает Docker на ПК пользователя**:
он скачивает файлы по встроенному каталогу и проверяет SHA-256 автоматически.

Из корня репозитория с доступом к Docker и интернету:

```powershell
.\tools\offline-image\build.ps1
```

Инструмент использует закреплённую Astra из `DockerBuildSettings.DefaultBaseImage`:

- получает полный набор runtime deb-пакетов через apt этой Astra;
- собирает scrot из закреплённого коммита, включая в архив лицензию и исходники;
- формирует каталог manifest/config/layers базового образа;
- проверяет оригинальные установщики corefonts по опубликованным SHA-256 Winetricks;
- сохраняет каталог и небольшой scrot-архив в `gui/V8Ci.Gui/Assets/Offline/`.

Пакеты, базовые слои и установщики шрифтов не включаются в EXE. Их публичные
immutable URL и контрольные суммы записаны в `catalog.json`. Шрифты скачиваются
из независимого публичного зеркала, закреплённого по commit; оригинальные `.exe`
не изменяются. Windows их не запускает: в автономной сборке их читает Linux cabextract.

`-SkipPrepare` обновляет каталог по уже подготовленным пакетам/scrot в
`build/offline-image/`; не выполняет apt/компиляцию повторно.

Для фактической проверки загрузки на ПК и повторного использования файлов:

```powershell
$env:V8CI_OFFLINE_LIVE_ROOT = "$PWD\build\offline-gui-live"
$env:V8CI_OFFLINE_VERIFY_DOCKER = '1'
dotnet test gui/V8Ci.Gui.Tests --filter FullyQualifiedName~OfflinePreparationLiveTests
```

Переменная `V8CI_OFFLINE_VERIFY_DOCKER=1` включает только дополнительную проверку
сформированного архива через локальный `docker load`. Сама подготовка GUI от
Docker не зависит. Тестовая папка должна быть отдельной от пользовательских данных.

Системный слой из подготовленных GUI файлов проверяется отдельно:

```powershell
.\tools\offline-image\verify-system.ps1
```

Сборка использует `--network=none --pull=false --no-cache`, локальный индекс
пакетов и `apt --no-download`. Архивы копируются в apt cache **после**
`apt update`: обработчик `docker-clean` в Astra очищает этот cache при обновлении
индекса. Проверяются запуск scrot и наличие Arial, Times New Roman, Courier New.

Ручной workflow `offline-image-components` повторяет подготовку и автономную
установку на чистом GitHub runner; результат каталога остаётся артефактом для
проверки перед обновлением встроенных ресурсов. GUI не обращается к Actions API.
