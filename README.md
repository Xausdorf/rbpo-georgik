# GetFast · Доставка и управление доступом

GetFast помогает городской курьерской службе вести посылку с момента оформления до вручения или возврата. Отправитель получает трек-номер и код, диспетчер назначает курьера. Получатель следит за доставкой без регистрации и сообщает код курьеру при встрече.

В этой ветке появился **администратор**. Он приглашает курьеров и диспетчеров, завершает сеансы, блокирует и восстанавливает аккаунты, рассматривает обращения и проверяет журнал. Задания по-прежнему распределяет диспетчер. [Инструкция для администратора](docs/administration.md) показывает, как провести разбор жалобы и передать незавершённые доставки.

Изменения сделаны после ЕК3. У [исходного снимка ЕК3](https://github.com/Xausdorf/rbpo-georgik/tree/a29d4ae6f8aff422bfd946013f646c4c7f0452bf) своё [решение о выпуске](docs/release-decision.md). Оно относится только к проверенному тогда образу.

| Что искать | Где смотреть |
| --- | --- |
| Что изменилось | [Проверка новой версии](docs/admin-verification.md), [запуск Actions](https://github.com/Xausdorf/rbpo-georgik/actions/runs/49542035333), [маршруты](src/GetFast.Api/Endpoints/AdminEndpoints.cs), [реализация](src/GetFast.Api/Administration), [тесты](tests/GetFast.Api.Tests/AdminTests.cs) |
| Проверки ЕК3 | [Индекс ЕК3](docs/evidence-index.md) связывает восемь проверок с кодом и отчётами. В [реестре](docs/findings-register.md) разобраны семь находок и ограничения проверок |
| Устройство сервиса | [Паспорт](PROJECT.md), [требования SR](docs/security-requirements.md), [потоки данных и угрозы T](docs/threat-model.md), [решения D](docs/design-decisions.md) |
| Реализация | [Методы API](src/GetFast.Api/Endpoints/RoleEndpoints.cs), [правила доставки](src/GetFast.Api/Delivery/DeliveryService.cs), [хранилище](src/GetFast.Api/Data), [тесты](tests/GetFast.Api.Tests) |
| Автоматизация | [GitHub Actions](.github/workflows/verify.yml), [сценарий проверки](scripts/verify.sh), [отчёты новой версии](evidence/admin), [отчёты ЕК3](evidence/ek3), [предыдущий запуск CI](evidence/rc), [состояние до обновления](evidence/before) |
| Команда | [Вклад M1, M2 и M3](CONTRIBUTIONS.md), [использование ИИ](AI_USAGE.md) |

## Как получить проверенную версию

Из корня этой ветки выполните команды ниже. Сравнение охватывает исходники, сценарии и настройки сборки. Документация и отчёты сохранены после проверки кода.

```bash
candidate=$(cat evidence/admin/commit.txt)
git show -s --format='%H' "$candidate"
git diff --exit-code "$candidate" HEAD -- src tests scripts .github .config .dockerignore .env.example compose.yaml Dockerfile global.json GetFast.sln
```

Ожидаем SHA из отчёта и пустой diff с кодом выхода 0. Для проверки всех сохранённых файлов на Linux выполните `(cd evidence && sha256sum -c SHA256SUMS)`, на macOS используйте `(cd evidence && shasum -a 256 -c SHA256SUMS)`. Каждая строка должна закончиться на `OK`.

### Как сверить образ без Docker

В этом запуске Docker указывает SHA-256 манифеста OCI, а Trivy указывает SHA-256 конфигурации внутри него. Из корня репозитория можно проверить обе связи. При успехе появится строка «Образ подтверждён» и два полных хеша.

```bash
python3 - <<'PY'
from pathlib import Path
import hashlib, json
root = Path("evidence/admin")
def report(name):
    return json.loads((root / name).read_bytes())
manifest = (root / "manifest.oci.json").read_bytes()
ref = (root / "image-id.txt").read_text().strip()
assert ref == "sha256:" + hashlib.sha256(manifest).hexdigest()
if (root / "image-context.json").is_file():
    assert ref == report("image-context.json")["image"]
config = json.loads(manifest)["config"]["digest"]
assert config == report("image.json")["Metadata"]["ImageID"]
if (root / "sbom.cdx.json").is_file():
    properties = report("sbom.cdx.json")["metadata"]["component"]["properties"]
    assert [config] == [p["value"] for p in properties if p["name"] == "aquasecurity:trivy:ImageID"]
print("Образ подтверждён", ref, config)
PY
```

## Локальный запуск

Для разработки нужны Docker с Linux-контейнерами, Compose v2, Bash, OpenSSL и curl с поддержкой `--retry-all-errors`. При первом запуске Docker скачает образы, а сборка восстановит пакеты. Чтобы Compose не подключил старый том с другими паролями, для новой учебной базы задайте отдельное имя проекта. Выполняйте команды в одной оболочке. При повторном запуске используйте то же имя. Все данные в примерах вымышленные.

```bash
export COMPOSE_PROJECT_NAME="getfast-demo-$(openssl rand -hex 4)"
echo "$COMPOSE_PROJECT_NAME"
bash scripts/setup-env.sh
docker compose config -q
docker compose up --build -d
docker compose ps
curl --retry 15 --retry-delay 2 --retry-all-errors -fsS http://127.0.0.1:8080/health
```

В списке контейнеров должны появиться `api` и `postgres`. Пока идут миграции, первый запрос иногда обрывается. curl повторит его через две секунды. Готовый сервис вернёт `{"status":"healthy"}`. Если работающий API потеряет связь с базой, `/health` ответит `503`.

В Development откройте [Swagger UI](http://127.0.0.1:8080/swagger). Compose привязывает порты 8080 и 5432 к `127.0.0.1`. Если они заняты, смените `API_PORT` и `POSTGRES_PORT` в `.env` и подставьте новый порт API в адрес. Правила допуска для изолированного стенда DAST на эту конфигурацию не распространяются.

При обновлении используйте прежнее имя проекта Compose. Скрипт сохраняет прежние значения в `.env` и добавляет `SEED_ADMIN_EMAIL` и `SEED_ADMIN_PASSWORD`, если обе переменные отсутствуют. Пользователям со старыми JWT нужно заново войти. Если файл остался с ЕК1, создайте отдельный `DELIVERY_KEY` командой `openssl rand -hex 48`. Для JWT и HMAC нужны разные ключи длиной от 32 байт каждый. Начальные пароли сотрудников должны совпадать с паролями в томе БД. Не публикуйте `.env`, заголовки авторизации и тела с кодами. Команда `docker compose down` остановит сервис и сохранит том.

## Как войти администратором

В `POST /auth/login` передайте `email` и `password` из `SEED_ADMIN_EMAIL` и `SEED_ADMIN_PASSWORD`. Нажмите Authorize, вставьте `accessToken`, выполните `GET /admin/users`. Для нового курьера отправьте `{"email":"new@example.invalid"}` в `POST /admin/couriers`. Сотрудник установит пароль при [активации приглашения](docs/administration.md#приглашение-сотрудника). В учебной версии почту заменяет файл внутри контейнера. В Production этот канал отключён.

## Как провести посылку через Swagger

1. Через `POST /auth/register` зарегистрируйте отправителя с учебной почтой и новым паролем. Войдите через `POST /auth/login`. В поле Authorize вставьте только значение `accessToken`. Для смены роли нажмите Logout, войдите с реквизитами сотрудника из `.env` и укажите новый токен.
2. От имени отправителя выполните `POST /shipments` с примером ниже. В ответе `201` будут GUID, цена 140 ₽, трек и код. Запомните код на время демонстрации. В `GET /shipments/{id}` его уже нет.

   ```json
   {
     "pickup": "Demo A", "recipient": "Test", "address": "Demo B",
     "phone": "00000001234", "weight": 2, "zone": 1,
     "dimensions": "1x2x3", "declaredValue": 500
   }
   ```

3. Войдите как диспетчер. Возьмите GUID курьера из `GET /dispatch/couriers` и передайте `{"courierId":"<GUID>"}` в `POST /dispatch/shipments/{id}/assign`. После ответа `204` курьер сможет открыть `GET /courier/tasks/{id}` и выполнить `POST /courier/tasks/{id}/pickup`. После забора это задание вернёт `404`.
4. Диспетчер повторяет назначение для доставки. В статусе `InTransit` курьер вызывает `POST /courier/tasks/{id}/deliver` с `{"code":"<шесть цифр>"}`. Передавайте код строкой, чтобы сохранить нули слева. При успехе сервер вернёт `204`, при повторе `404`. По `GET /track/{trackNumber}` без входа видны только статус `Delivered`, дата и число попыток.

**Если получателя нет дома.** На другой посылке в `InTransit` курьер вызывает `POST /courier/tasks/{id}/failed` с `{"reason":"Absent"}`. В `POST /track/{trackNumber}/reschedule` получатель передаёт `lastFour` со значением `"1234"` и новую будущую дату `expected` в формате YYYY-MM-DD. Диспетчер назначает повторную доставку.

После неудачи вместо нового назначения диспетчер может начать возврат через `POST /dispatch/shipments/{id}/return`. Нужны `courierId` и причина `reason`. Допустимы `Refused`, `AttemptsExhausted` и, после пяти ошибок ввода кода, `Blocked`. Назначенный курьер завершает возврат через `POST /courier/tasks/{id}/return`.

## Тесты и короткая демонстрация

Установите .NET SDK 10.0.405 и проверьте доступ к Docker. Для интеграционных тестов Testcontainers сам поднимет PostgreSQL 17. До защиты выполните полный прогон, чтобы пакеты и образы остались в кеше.

```bash
dotnet restore GetFast.sln --locked-mode
dotnet build GetFast.sln -c Release --no-restore
dotnet test GetFast.sln -c Release --no-build
```

Ожидаем 89 успешных тестов без пропусков. Для демонстрации выберите нужную команду. Каждая запускает ровно один тест.

```bash
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~BanBeforeWrite
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~Case_AssignedReviewerOnly
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~RealGuid_DistinguishesFallback
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~Reassignment_WhileOldCourier
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~TenConcurrentWrongCodes
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~QuotaSurvivesReissue
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~PublicView_OnlyThreeFields
dotnet test GetFast.sln -c Release --no-build --filter FullyQualifiedName~DispatchAndCourier
```

| Фрагмент имени | Что показать в [тесте](tests/GetFast.Api.Tests/DeliveryTests.cs) |
| --- | --- |
| [`BanBeforeWrite`](tests/GetFast.Api.Tests/AdminTests.cs) | Запрос уже прошёл проверку токена, но до записи сотрудника заблокировали. Запрос отклонён, задание сохранено |
| [`Case_AssignedReviewerOnly`](tests/GetFast.Api.Tests/AdminTests.cs) | Жалоба после вручения, передача дела второму администратору и одно итоговое решение |
| `RealGuid` | Почему `401` можно получить даже по отсутствующему пути. Владелец читает настоящую посылку, курьер и другой отправитель получают разные отказы |
| `Reassignment` | Между чтением и записью сменился курьер. Первый получил `409`, событие забора появилось только после действия второго |
| `TenConcurrent` | Из десяти одновременных запросов пять зачтены как ошибки, остальные пять получили `409`. В журнале одна блокировка |
| `QuotaSurvives` | После перевыпуска и смены курьера пятая ошибка закрывает вручение даже по правильному коду |
| `PublicView` | Восемь треков проверены на повторы, соседние значения и постоянный шаг. Публичный ответ содержит три поля, переносы ограничены |
| `DispatchAndCourier` | Для чужого, отсутствующего и закрытого задания курьер получает пустой `404`. Своё активное задание он видит |

## Личная сверка для исходного снимка ЕК3

Для M1 полезно сопоставить `RealGuid` и `DispatchAndCourier` с F1, затем сверить пакеты Identity до обновления и после него. Для M2 важны порядок записей в `Reassignment`, проверка образа и условия отзыва исключения F4. Для M3 стоит сопоставить лимит и журнал в `TenConcurrent` и `QuotaSurvives` с семью снимками из F7. Пять сообщений ZAP о входе сами по себе ничего не говорят о хранении кода.

Фактические результаты самостоятельной проверки участники фиксируют в [AI_USAGE](AI_USAGE.md) с датой, версией, выводом и ссылкой. Сведения о личной работе над свойством и автоматизированной проверкой собраны в [CONTRIBUTIONS](CONTRIBUTIONS.md). За 48 часов до защиты команда передаёт доступный URL и полный SHA итогового снимка с материалами либо тег `ek3`.

## Полная проверка

Запуск из VM на Ubuntu 24.04 ARM64 использовал Docker 29.1.3, Bash, Git с полной историей, Python 3, OpenSSL и .NET SDK 10.0.405. Понадобится доступ к NuGet, реестрам образов и базе Trivy. Чтобы поиск секретов охватил ту же историю, создайте отдельную копию из корня репозитория и переключитесь на проверенный SHA.

```bash
candidate=$(cat evidence/admin/commit.txt)
git clone --no-local . ../getfast-check
cd ../getfast-check
git switch --detach "$candidate"
bash scripts/verify.sh
cat reports/status.txt
```

Каталог `reports` до запуска должен быть пустым или отсутствовать. Восемь нулей означают, что все этапы отработали. Сами результаты сверяйте по [отчёту](docs/admin-verification.md). При пересборке могут измениться ID образа и база уязвимостей. Если Docker и Trivy показывают разные ID, извлеките манифест из экспорта этого запуска и выполните проверку выше, заменив `evidence/admin` на `reports`.

```bash
ref=$(cat reports/image-id.txt)
docker save getfast:candidate | tar -xOf - "blobs/sha256/${ref#sha256:}" > reports/manifest.oci.json
```

Если Docker сразу показывает ID конфигурации, сравните его напрямую с `Metadata.ImageID`, свойством `aquasecurity:trivy:ImageID` и полем `image` в `image-context.json`. Для нового образа с другим типом манифеста связь нужно установить заново.

Для отдельного запуска DAST в чистой копии на Linux выполните `mkdir -p reports`, затем `docker build -q . > reports/image-id.txt` и `bash scripts/dast.sh`. В `dast.json` и `code-check.json` ожидаем `complete: true`. Сверьте статусы HTTP, счётчик прокси и семь проверок БД и логов. Для приглашения дополнительно проверьте поле `invite` в `dast.json`.
