# ToDoWizard

Персональный local-first менеджер задач. Сейчас в репозитории есть архитектура и стартовая страница standalone Blazor WebAssembly. Этапы реализации описаны в [плане разработки](docs/development-plan.md).

## Локальный запуск

Установите [SDK .NET 10.0.404](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). Версия SDK задана в `global.json`. Для первой загрузки пакетов нужен доступ к NuGet.org.

```sh
dotnet restore ToDoWizard.slnx --locked-mode
dotnet run --project src/ToDoWizard.Web --no-restore
```

Откройте [http://localhost:5070](http://localhost:5070). Порт задан в профиле `http` в `launchSettings.json`. Для локального запуска достаточно SDK.

## Сборка и проверка

GitHub Actions выполняет те же команды после восстановления пакетов. Для smoke-теста на macOS или Linux нужен Python 3.9 или новее.

```sh
dotnet build ToDoWizard.slnx --configuration Release --no-restore
python3 -m unittest discover -s tests/ToDoWizard.Web.Smoke -p 'test_*.py'
```

Smoke-тест запускает dev-сервер на свободном loopback-порту и проверяет документ, скрипт загрузки Blazor и таблицу стилей.

Конфигурация браузерного клиента публична. Пароли, ключи и сертификаты нельзя класть в `wwwroot` или отслеживаемые файлы. Для локальных секретов будущего сервера используйте переменные окружения или .NET User Secrets.

