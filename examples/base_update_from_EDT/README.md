# Обновление файловой базы из EDT

Пример обновляет базу `F:\1C\Base\RT\sppr_rt_dev5` конфигурацией из
`F:\1C\Projects\RT_VT\sppr_gitflic\src\cf\sppr`.

Перед запуском завершите сеансы пользователей базы и сделайте резервную копию. Обновление
выполняется непосредственно в рабочей базе.

```powershell
Set-Location F:\1C\Projects\v8-ci\examples\base_update_from_EDT

F:\1C\Projects\v8-ci\target\release\v8-ci.exe `
  --config v8ci.yaml `
  --policy host-policy.yaml `
  run update-sppr-dev5 `
  --profile local
```

`v8-ci` выполнит pipeline `update-sppr-dev5`, который загрузит только source set `sppr` через
локальный `tools/v8-runner.exe`. Policy передаёт системный `PATH`, чтобы EDT мог найти Java.
Тесты и расширение YAXUNIT не запускаются.
