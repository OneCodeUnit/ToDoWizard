# ToDoWizard

Персональный local-first менеджер задач на standalone Blazor WebAssembly. В приложении доступны списки, сроки, завершение задач, поиск по названиям и заметкам, отмена удаления и оформление по системной настройке или выбранной теме. Задачи хранятся в IndexedDB профиля браузера. Установка PWA и офлайн-запуск предусмотрены на следующем этапе [плана разработки](docs/development-plan.md).

## Локальный запуск

Установите [актуальный стабильный SDK .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). `global.json` допускает стабильные SDK ветки 10.0 начиная с 10.0.404 и выбирает самый новый из установленных. Для восстановления пакетов нужен доступ к NuGet.org.

```sh
dotnet restore ToDoWizard.slnx --force-evaluate
dotnet run --project src/ToDoWizard.Web --no-restore
```

Для библиотек Blazor задан диапазон `10.0.*`. Команда восстановления заново подбирает последние стабильные патчи этой ветки. CI выполняет тот же шаг перед сборкой и тестами. Когда исправление выходит в ветке 10.0, достаточно повторить восстановление и пересобрать приложение.

Откройте [http://localhost:5070](http://localhost:5070). Порт задан в профиле `http` в `launchSettings.json`. Для локального запуска достаточно SDK.

## Сборка и проверка

GitHub Actions выполняет сборку, доменные и браузерные тесты. Для браузерных тестов на macOS или Linux нужны Python 3.10 или новее и тестовый Chromium.

```sh
dotnet build ToDoWizard.slnx --configuration Release --no-restore
dotnet test ToDoWizard.slnx --configuration Release --no-build
python3 -m venv .venv
.venv/bin/python -m pip install -r tests/ToDoWizard.Web.E2E/requirements.txt
.venv/bin/python -m playwright install --only-shell chromium
.venv/bin/python -m unittest discover -s tests/ToDoWizard.Web.E2E -p 'test_*.py'
```

Браузерные тесты запускают dev-сервер на свободном loopback-порту. Они проверяют интерфейс на обычной и мобильной ширине, работу с клавиатуры и сохранность IndexedDB при перезапуске, миграции, работе в нескольких вкладках и откате транзакции.

Конфигурация браузерного клиента публична. Пароли, ключи и сертификаты нельзя класть в `wwwroot` или отслеживаемые файлы. Для локальных секретов будущего сервера используйте переменные окружения или .NET User Secrets.

