# GetFast · ЕК3

Учебное API курьерской доставки. Отправитель оформляет посылку, диспетчер назначает курьера, курьер подтверждает вручение одноразовым кодом. Получатель проверяет статус по трек-номеру без входа.

**С чего начать** — [индекс свидетельств](docs/evidence-index.md) связывает требования с тестами и первичными результатами. [Реестр](docs/findings-register.md) объясняет сигналы сканеров. [Решение о выпуске](docs/release-decision.md) показывает, какие условия выполнены и где заканчивается допуск.

| Материалы | Ссылки |
| --- | --- |
| Продукт и безопасность | [Паспорт](PROJECT.md) · [SR-01–10](docs/security-requirements.md) · [T-01–10 и схема](docs/threat-model.md) · [D-01–03](docs/design-decisions.md) |
| Реализация | [API](src/GetFast.Api/Endpoints/RoleEndpoints.cs) · [Правила доставки](src/GetFast.Api/Delivery/DeliveryService.cs) · [БД](src/GetFast.Api/Data) · [Тесты](tests/GetFast.Api.Tests) |
| Проверки | [Workflow](.github/workflows/verify.yml) · [Сценарий CI](scripts/verify.sh) · [Исходные отчёты](evidence/rc) · [Состояние до обновления](evidence/before) |
| Команда | [Вклад M1–M3](CONTRIBUTIONS.md) · [Использование ИИ](AI_USAGE.md) |

## Как получить проверенную версию

Начните с чистого клона сдаваемого снимка. Полный SHA проверенного кода лежит в [commit.txt](evidence/rc/commit.txt). Коммит с материалами защиты содержит те же исходники и тесты. Проверьте это из корня репозитория.

```bash
candidate=$(cat evidence/rc/commit.txt)
git show -s --format='%H %s' "$candidate"
git diff --exit-code "$candidate" HEAD -- src tests scripts .github .config .dockerignore .env.example compose.yaml Dockerfile global.json GetFast.sln
```

Ожидается пустой diff и код выхода 0. Для проверки контрольных сумм на Linux выполните `(cd evidence && sha256sum -c SHA256SUMS)`, на macOS — `(cd evidence && shasum -a 256 -c SHA256SUMS)`.

## Локальный запуск

Понадобятся Docker с Linux-контейнерами и Compose v2, Bash и OpenSSL. Для тестов нужен .NET SDK 10.0.405 с доступом к Docker. Первый запуск скачивает пакеты и образы. Используйте отдельную рабочую копию, чистую тестовую БД и только вымышленные данные.

```bash
bash scripts/setup-env.sh
docker compose config -q
docker compose up --build -d
docker compose ps
curl --retry 15 --retry-delay 2 --retry-connrefused -fsS http://127.0.0.1:8080/health
```

Ожидаются два запущенных контейнера и `{"status":"healthy"}`. При недоступной БД работающий API отвечает `503`. Локальный [Swagger](http://127.0.0.1:8080/swagger) доступен в Development. Compose публикует только loopback, по умолчанию порты 8080 и 5432. Если они заняты, смените `API_PORT` и `POSTGRES_PORT` в локальном `.env`.

Сценарий не заменяет существующий `.env`. В старом файле ЕК1 потребуется добавить `DELIVERY_KEY` из отдельного `openssl rand -hex 48`. Ключи JWT и HMAC должны различаться и иметь длину от 32 байт каждый. Начальные пароли привязаны к данным в томе. Не публикуйте `.env`, авторизационные заголовки и тела с кодами. `docker compose down` останавливает стенд с сохранением тома.

## Один полный сценарий в Swagger

1. Создайте отправителя через `POST /auth/register` с учебным email и новым паролем. Войдите через `POST /auth/login`. В Authorize вставьте только значение `accessToken`. Для смены роли выполните Logout и войдите под нужной учётной записью из локального `.env`.
2. Отправителем вызовите `POST /shipments` с телом ниже. Ожидается `201`, цена 140 ₽, GUID, трек и код. Сохраните код только на время демонстрации. Карточка владельца по `GET /shipments/{id}` его уже не возвращает.
3. Под диспетчером получите GUID курьера через `GET /dispatch/couriers`. Передайте его в `POST /dispatch/shipments/{id}/assign` как `{"courierId":"<GUID>"}`. Ожидается `204`. Курьер читает `GET /courier/tasks/{id}` и выполняет `POST /courier/tasks/{id}/pickup`. После забора прежнее задание возвращает `404`.
4. Диспетчер повторяет назначение для доставки. Курьер вызывает `POST /courier/tasks/{id}/deliver` с `{"code":"<шесть цифр>"}`. Код передаётся строкой, чтобы сохранить начальные нули. Ожидается `204`. Повторный запрос курьера получает `404`. По `GET /track/{trackNumber}` видны только `Delivered`, дата и число попыток.
5. Альтернативный путь начинается в `InTransit`. Курьер вызывает `/failed` с `{"reason":"Absent"}`. Получатель отправляет в `POST /track/{trackNumber}/reschedule` последние четыре цифры в `lastFour` и новую будущую дату `expected` в формате YYYY-MM-DD. Диспетчер повторяет назначение или оформляет возврат через `POST /dispatch/shipments/{id}/return` с `courierId` и причиной `Refused`, `AttemptsExhausted` либо `Blocked`. Завершает возврат назначенный курьер через `POST /courier/tasks/{id}/return`.

```json
{
  "pickup": "Demo A", "recipient": "Test", "address": "Demo B",
  "phone": "00000001234", "weight": 2, "zone": 1,
  "dimensions": "1x2x3", "declaredValue": 500
}
```

## Тесты и короткая демонстрация

```bash
dotnet restore GetFast.sln --locked-mode
dotnet build GetFast.sln -c Release --no-restore
dotnet test GetFast.sln -c Release --no-build
```

Testcontainers поднимает собственный PostgreSQL 17. Запускать Compose для этих тестов не нужно. До демонстрации выполните полный прогон, чтобы пакеты и образы были в кеше. Для отдельного фрагмента выберите одну строку.

```bash
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~RealGuid_DistinguishesFallback
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~Reassignment_WhileOldCourier
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~TenConcurrentWrongCodes
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~QuotaSurvivesReissue
```

Каждая команда должна выполнить один тест без ошибки. Первый различает отсутствие маршрута, чужой объект и допустимое чтение. Второй удерживает старую запись до переназначения, затем проверяет отказ и журнал. Третий проверяет пять зафиксированных ошибок из десяти конкурентных запросов. Четвёртый проверяет, что перевыпуск и смена курьера не восстановили лимит.

## Личная сверка перед сдачей

Для каждого участника достаточно общего журнала. После самостоятельной проверки сохраните в [AI_USAGE](AI_USAGE.md) конкретное наблюдение, дату, версию и ссылку на результат. Если вклад дополнен, обновите [CONTRIBUTIONS](CONTRIBUTIONS.md). Сдавайте полный SHA уже с этими записями.

| Участник | Что воспроизвести и объяснить | Как проверить решение о выпуске |
| --- | --- | --- |
| M1 | `RealGuid` и `DispatchAndCourier`. Почему 401 не подтверждает наличие маршрута и чем отличается 403 от 404 | Сопоставить строки Identity в старом и новом SCA с составом образа. Проверить, какие права имел процесс при DAST |
| M2 | `Reassignment_WhileOldCourier`. Найти точку паузы и объяснить, почему третий элемент журнала принадлежит переназначению, а не забору | Сверить ID образа в трёх отчётах. Указать, какое изменение среды отменит исключение F4 |
| M3 | `TenConcurrentWrongCodes` и `QuotaSurvives`. Сопоставить счётчик, события и отказ по правильному коду | Проверить границы поиска в дампе и логах. Объяснить, почему пять уведомлений ZAP не подтверждают и не опровергают утечку кода |

## Полная проверка

Запускайте на отдельном Linux/amd64 с Docker, Bash, Python 3, OpenSSL, .NET SDK 10.0.405, полной историей Git и доступом к NuGet, реестрам образов и БД Trivy. Для точного повтора исходного диапазона поиска секретов запустите в новом каталоге из корня клона.

```bash
git worktree add --detach ../getfast-check "$(cat evidence/rc/commit.txt)"
cd ../getfast-check
bash scripts/verify.sh
cat reports/status.txt
```

Сценарий требует пустого каталога `reports`. Восемь нулевых кодов подтверждают исполнение. Проверяйте отдельно содержимое [тестов](evidence/rc/tests.trx), [анализа исходников](evidence/rc/sast.sarif), [поиска секретов](evidence/rc/secrets.json), [NuGet](evidence/rc/sca.json), [Trivy](evidence/rc/image.json), [SBOM](evidence/rc/sbom.cdx.json) и [DAST](evidence/rc/dast.json). Список уязвимостей со временем меняется. Локальная пересборка может дать другой Image ID. В пределах одного запуска ID должен совпасть в отчётах образа и стенда.

Чтобы повторить только DAST в отдельной копии на Linux, выполните `mkdir -p reports`, затем `docker build -q . > reports/image-id.txt` и `bash scripts/dast.sh`. Стенд использует только одноразовые контейнеры, приватную сеть и loopback. Успех требует `complete=true`, ожидаемых HTTP-кодов, работающего пассивного прокси и отсутствия выданных значений в проверенных данных. Уведомления ZAP разбираются отдельно.
