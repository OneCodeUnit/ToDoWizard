# ToDoWizard

Персональный local-first менеджер задач на standalone Blazor WebAssembly. Приложение поддерживает списки, сроки, завершение задач, поиск, отмену удаления и светлую и тёмную темы. Задачи хранятся в IndexedDB профиля браузера. Опубликованная сборка устанавливается как PWA и открывается без сети после подготовки ресурсов. [План разработки](docs/development-plan.md)

## Локальный запуск

Установите [актуальный стабильный SDK .NET 10](https://dotnet.microsoft.com/en-us/download/dotnet/10.0). `global.json` допускает стабильные SDK ветки 10.0 начиная с 10.0.404 и выбирает самый новый из установленных. Для восстановления пакетов нужен доступ к NuGet.org.

```sh
dotnet restore ToDoWizard.slnx --force-evaluate
dotnet run --project src/ToDoWizard.Web --no-restore
```

Для библиотек Blazor задан диапазон `10.0.*`. Команда восстановления заново подбирает последние стабильные патчи этой ветки. CI выполняет тот же шаг перед сборкой и тестами. Когда исправление выходит в ветке 10.0, достаточно повторить восстановление и пересобрать приложение.

Откройте [http://localhost:5070](http://localhost:5070). Порт задан в профиле `http` в `launchSettings.json`. Для локального запуска достаточно SDK.

## Установка и офлайн-запуск

Для проверки офлайн-режима опубликуйте сборку и запустите статический сервер Python 3.11 или новее на отдельном локальном адресе. На удалённом сервере отдавайте каталог `wwwroot` из результатов публикации по HTTPS из корня сайта.

```sh
dotnet publish src/ToDoWizard.Web --configuration Release --no-restore
python3 -m http.server 5080 --protocol HTTP/1.1 --bind 127.0.0.1 --directory src/ToDoWizard.Web/bin/Release/net10.0/publish/wwwroot
```

Откройте [http://127.0.0.1:5080](http://127.0.0.1:5080) с подключённой сетью и дождитесь статуса «Офлайн-запуск готов». Установить приложение можно из меню браузера. На iPhone в Safari выберите «Поделиться» → «На экран Домой» и включите «Открыть как веб-приложение». Локальные данные привязаны к адресу приложения и профилю браузера. [Инструкция Apple](https://support.apple.com/ru-ru/guide/iphone/iphea86e5236/ios)

Service worker обновляется при посещении сайта или по кнопке «Проверить обновления». Когда новая версия готова, сохраните правки, закройте все окна и вкладки ToDoWizard и откройте приложение снова. Если загрузка обновления прервётся, текущая версия продолжит работать. В режиме `dotnet run` ресурсы загружаются напрямую с dev-сервера.

## Сборка и проверка

Локальный запуск API, применение миграций и тесты с PostgreSQL описаны отдельно. [Сервер синхронизации](docs/server.md)

GitHub Actions выполняет сборку, доменные и браузерные тесты. Для браузерных тестов на macOS или Linux нужны Python 3.10 или новее и тестовый Chromium.

```sh
dotnet build ToDoWizard.slnx --configuration Release --no-restore
dotnet test ToDoWizard.slnx --configuration Release --no-build
dotnet publish src/ToDoWizard.Web --configuration Release --no-restore
python3 -m venv .venv
.venv/bin/python -m pip install -r tests/ToDoWizard.Web.E2E/requirements.txt
.venv/bin/python -m playwright install --only-shell chromium
.venv/bin/python -m unittest discover -s tests/ToDoWizard.Web.E2E -p 'test_*.py'
```

Браузерные тесты поднимают локальные серверы для разработки и опубликованной сборки. Они проверяют интерфейс на обычной и мобильной ширине, сохранность IndexedDB, офлайн-запуск после перезапуска браузера и обновление сборки при открытых вкладках и сбоях загрузки.

Конфигурация браузерного клиента публична. Пароли, ключи и сертификаты нельзя класть в `wwwroot` или отслеживаемые файлы. Для локальных секретов будущего сервера используйте переменные окружения или .NET User Secrets.

