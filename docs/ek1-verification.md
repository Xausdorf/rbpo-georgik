# Как запускали GetFast на ЕК1

В октябре команда проверила две версии. Первая запускалась в Docker на Mac. Во второй появились вход и роли, но в этот раз на Windows удалось выполнить только часть проверок. Результаты для ЕК3 приведены в [индексе свидетельств](evidence-index.md).

## Проверка основы main от 05.10.2026

В коммит `e6e9ee5a1117667892308fccfbc01659aec49b68` уже вошёл PR №2 с частью D-02. В октябрьском PR с протоколом менялись только документы и презентация. Исходники, тесты и настройки совпадали с этим коммитом. Для проверки использовали Windows и .NET SDK 10.0.401.

| Команда | Результат |
| --- | --- |
| `dotnet build GetFast.sln -c Release -warnaserror` | Успех, 0 ошибок, 0 предупреждений |
| `dotnet test GetFast.sln -c Release --no-build --filter "FullyQualifiedName~ConfigurationTests"` с TRX-отчётом | Все 6 тестов прошли без БД, 0 ошибок и 0 пропусков |
| `dotnet test GetFast.sln -c Release --no-build --list-tests` | Команда нашла 52 теста и вывела список без запуска |
| `dotnet tool restore` | Локальный `dotnet-ef` 10.0.12 восстановлен |
| `dotnet ef migrations has-pending-model-changes --project src/GetFast.Api --configuration Release --no-build` | Модель совпала с последней миграцией. Для `ConnectionStrings__DefaultConnection` взяли учебное значение. Подключение не требуется |
| `docker info` | Нет канала `dockerDesktopLinuxEngine`. Docker Desktop прервал запуск из-за ошибки сокета `dockerInference` |

Пока Docker Desktop не запускался, проверить вход и роли с PostgreSQL и показать контейнеры не удалось. Шесть тестов охватывали только конфигурацию. Команда EF Core сравнила модель с миграцией, но не применяла её к БД. Для защиты требовалось повторить полный прогон по [инструкции ЕК1](https://github.com/Xausdorf/rbpo-georgik/blob/f89c15476ddcc6830b1de9f3076d0af179755852/README.md) после восстановления Docker.

## Исторический протокол от 04.10.2026

### Проверенная область

Коммит `af43c8c0701808edf897b8919842f9b3e0892249` предшествовал PR №2. Для этого запуска использовали исходники, зависимости и конфигурацию контейнеров именно из него. Параметры локального `.env` в Git не хранили.

На Mac с arm64 стояли .NET SDK 10.0.401 и Docker Desktop с сервером 28.5.2. База работала на PostgreSQL 17-alpine. Стандартные порты были заняты. Для проекта Compose `getfast-georgii-ek1` выбрали 18080 для API и 55432 для PostgreSQL.

| Команда | Результат |
| --- | --- |
| `dotnet build GetFast.sln --configuration Release --warnaserror` | Успех, 0 ошибок, 0 предупреждений |
| `dotnet test GetFast.sln --configuration Release --no-build` с TRX-отчётом | Прошли все 7 тестов, 0 ошибок и 0 пропусков. Для интеграционных проверок запускали PostgreSQL через Testcontainers |
| `docker compose -p getfast-georgii-ek1 up --build -d` | Контейнеры API и PostgreSQL запущены, база healthy |
| `GET http://localhost:18080/health` | HTTP 200, `{"status":"healthy"}` |
| `GET http://localhost:18080/swagger/index.html` | HTTP 200 |
| `id` внутри контейнера API | UID 1654, пользователь app |

Три теста проверяли связь с БД, отказ подключения без раскрытия секретов и остановку при отсутствии строки подключения. Ещё четыре проверяли доступность Swagger UI и OpenAPI в Development и их отсутствие в Production.

### Что результат не подтверждает

В `af43c8c` ещё не было доставки, её миграций, входа, ролей и механизмов D-01, D-02 и D-03. Семь тестов не подтверждали выполнение требований с SR-01 по SR-10. Позже в main вошёл PR №2 с авторизацией. Проверки D-03 на этапе ЕК1 оставались в плане.

### Повторение команд

Для повтора откройте [инструкцию того коммита](https://github.com/Xausdorf/rbpo-georgik/blob/af43c8c0701808edf897b8919842f9b3e0892249/README.md), запустите Docker Desktop и задайте в `.env` значения `API_PORT=18080` и `POSTGRES_PORT=55432`. Команды `dotnet` требуют .NET 10 SDK. Для запуска одних контейнеров достаточно Docker.

```bash
docker compose -p getfast-georgii-ek1 up --build -d
curl --fail --show-error http://localhost:18080/health
dotnet build GetFast.sln --configuration Release --warnaserror
dotnet test GetFast.sln --configuration Release --no-build
```

Для другой версии запишите SHA и результаты отдельно. Локальные пути, пароли и файлы этих октябрьских прогонов в репозиторий не входят.
