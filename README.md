# Deferred Email Service

> Микросервис отложенной отправки email с гарантией **at-least-once** доставки, горизонтально масштабируемым воркером (lease-based claim) и обработкой сбоев через retry с exponential backoff и dead-letter.

[![.NET](https://img.shields.io/badge/.NET-11.0-512BD4)](https://dotnet.microsoft.com/)
[![PostgreSQL](https://img.shields.io/badge/PostgreSQL-16-336791)](https://www.postgresql.org/)
[![Tests](https://img.shields.io/badge/tests-unit%20%2B%20integration-brightgreen)](#testing-strategy)
[![License](https://img.shields.io/badge/license-MIT-blue)](#лицензия)

---

## TL;DR для рекрутера (30 секунд)

- **Что**: сервис отложенной отправки email на .NET 11 + PostgreSQL + Docker.
- **Демонстрирует**:
  - Микросервисную архитектуру: API (Razor Pages + Minimal API) и фоновый Worker.
  - Распределённую очередь на PostgreSQL через `SELECT ... FOR UPDATE SKIP LOCKED`.
  - **Lease-based claim** (`LockedUntil`) с автоматическим восстановлением «застрявших» писем.
  - **Resilience**: retry с exponential backoff + jitter, dead-letter после N попыток.
  - **Идемпотентность** на уровне БД: GUID + уникальный индекс + обработка race condition.
  - **Наблюдаемость**: structured logs (`ILogger`), partial indexes.
  - **Тесты**: unit на retry-политику, integration на claim-pattern через Testcontainers.
- **Масштабирование**: `docker compose up --scale worker=3` — без дублей (благодаря `SKIP LOCKED`).
- **Trade-offs**: осознанный выбор at-least-once вместо exactly-once, PostgreSQL-очереди вместо RabbitMQ, отказ от MediatR/CQRS (см. ADR).

---

## Архитектура
┌─────────────────┐ HTTP POST ┌─────────────────┐
│ Razor Pages UI │ ─────────────────────► │ Email.Api │
│ (браузер) │ │ (веб-сервис) │
└─────────────────┘ └────────┬────────┘
│ EF Core
▼
┌─────────────────┐
│ PostgreSQL │
│ (том) │
│ Emails │
│ DataProtection │
└────────┬────────┘
│ EF Core
│ (claim + recovery)
▼
┌─────────────────┐
│ Email.Worker │
│ (BackgroundService)
└────────┬────────┘
│ SMTP (MailKit)
▼
┌─────────────────┐
│ Gmail SMTP │
└─────────────────┘

text

### Компоненты

| Проект | Назначение |
|---|---|
| `DeferredEmailService.Shared` | Модель `EmailMessage`, `EmailDbContext`, миграции EF Core, `DataProtectionKey`. Общая библиотека для Api и Worker. |
| `DeferredEmailService.Api` | Razor Pages (форма) + Minimal API (`POST /api/emails`). Валидация, запись в БД, применение миграций при старте. |
| `DeferredEmailService.Worker` | `BackgroundService`. Claim писем через `FOR UPDATE SKIP LOCKED`, отправка через SMTP, retry с backoff, recovery протухших lease. |
| `DeferredEmailService.Tests` | Unit (xUnit + FluentAssertions) на retry-политику; integration (Testcontainers) на claim-pattern. |

### Статусная модель

| Статус | Значение | Кто ставит |
|---|---|---|
| `Pending` | Письмо создано, ждёт своей даты (`AvailableAt`) | API / Worker (при retry) |
| `Sending` | Воркер забрал письмо в работу, аренда (`LockedUntil`) активна | Worker (claim) |
| `Sent` | Успешно отправлено | Worker |
| `DeadLetter` | Исчерпаны попытки (`AttemptCount >= MaxAttempts`), требует ручного вмешательства | Worker |

**Поля надёжности:**

| Поле | Смысл |
|---|---|
| `AttemptCount` | Сколько раз пытались отправить. Растёт при каждом сбое. |
| `AvailableAt` | Когда воркер имеет право взять письмо. Новое письмо: `= ScheduledAt`. Retry: `= now + backoff`. |
| `LockedUntil` | Lease: до какого момента письмо «занято» воркером. Если истёк — recovery вернёт в `Pending`. |
| `IdempotencyKey` | GUID клиента. Уникальный индекс защищает от дублей на уровне БД. |

---

## Architecture Decision Records (ADR)

### ADR-001: Claim через `FOR UPDATE SKIP LOCKED`, а не через внешний брокер

**Контекст**: нужна очередь писем, которую могут обрабатывать N воркеров без дублей.

**Решение**: `SELECT ... FOR UPDATE SKIP LOCKED` в PostgreSQL + `UPDATE ... RETURNING` в одном statement.

**Альтернативы**:
- **RabbitMQ / Kafka / SQS** — брокер с готовой семантикой очереди.
- **Redis Streams** — consumer groups из коробки.
- **Hangfire / Quartz.NET** — планировщик с SQL-хранилищем.

**Почему выбрали PostgreSQL**:
- В проекте **уже есть** PostgreSQL. Отдельный брокер — это +1 компонент в ops (бэкапы, мониторинг, обновления, сеть).
- Для объёма «десятки–сотни писем в минуту» PostgreSQL справляется с запасом: partial index на `Pending` остаётся крошечным, lookup — микросекунды.
- `SKIP LOCKED` — идиоматичный PostgreSQL-способ, которым пользуются Rails (Solid Queue), Django (django-q), Sidekiq-подобные системы.

**Цена**:
- При недоступности БД очередь стоит целиком.
- Нет fanout: одно письмо — один consumer.
- При росте >1000 писем/сек — миграция на SQS/Service Bus.

---

### ADR-002: `LockedUntil` (lease) вместо «вечного» статуса `Sending`

**Контекст**: воркер может умереть между claim и отправкой. Письмо останется в `Sending` навсегда.

**Решение**: при claim ставим `LockedUntil = now + 5 минут`. Периодическая recovery-задача возвращает в `Pending` всё, у чего `LockedUntil < now`.

**Почему lease**:
- Это стандартный **visibility timeout** из AWS SQS, адаптированный под SQL.
- Воркер, упавший на 10 секунд, не блокирует письмо навсегда.
- Recovery — 10 строк SQL, а не отдельный сервис.

**Цена**: `Sending` — транзитный статус, `at-least-once` гарантия: при recovery письмо может уйти дважды (см. ADR-004).

---

### ADR-003: Идемпотентность через GUID клиента + уникальный индекс

**Контекст**: пользователь может нажать «Отправить» дважды, нажать F5 после POST, или сеть моргнёт так, что клиент повторит запрос.

**Решение**: Razor-форма генерирует `IdempotencyKey = Guid.NewGuid()` в `OnGet` и кладёт в hidden-поле. API/OnPost ищет письмо с этим ключом: если найдено — возвращает существующее; если нет — создаёт. На `IdempotencyKey` — уникальный индекс, ловит race condition (`23505`).

**Альтернативы**:
- **Естественный ключ** (`To + Subject + Body + ScheduledAt`) — два валидных письма с одинаковыми полями схлопнутся в одно.
- **Только клиентский GUID без индекса** — race condition при параллельных запросах.
- **Только серверный GUID** — F5 после POST создаст дубль.

**Почему так**:
- GUID — это **идентификатор намерения**, а не письма.
- Уникальный индекс в БД — единственный надёжный способ поймать гонку.

**Цена**: клиент должен передавать GUID. Для REST API это стандартный паттерн (`Idempotency-Key` header).

---

### ADR-004: at-least-once, а не exactly-once

**Контекст**: нужна гарантия доставки. exactly-once (письмо уходит ровно один раз) требует распределённой транзакции между БД и SMTP.

**Решение**: **at-least-once**. Письмо может уйти дважды в редких случаях (воркер отправил, но упал до `UPDATE Status = 'Sent'`).

**Почему не exactly-once**:
- SMTP не поддерживает транзакции. Между `SendAsync` и `UPDATE` всегда есть окно.
- 2PC (two-phase commit) с SMTP не существует.
- exactly-once в распределённых системах — это **иллюзия**; корректная формулировка — «at-least-once + идемпотентный consumer».

**Цена**: возможны дубли при сбое. Это стандарт индустрии (Stripe, SendGrid, SES работают так же).

---

### ADR-005: Отказ от MediatR / Clean Architecture / CQRS

**Контекст**: 4 поля формы, один эндпоинт, одна фоновая задача.

**Решение**: вертикальный срез. Razor Page + Minimal API. EF Core напрямую в handler'ах.

**Альтернативы**:
- **Clean Architecture** — 3–4 проекта, 2–3 интерфейса на операцию, автомапперы.
- **CQRS + MediatR** — `Command`, `Handler`, `Validator`, `Response` на каждую операцию.
- **Vertical Slice** (наш выбор) — один файл на фичу, EF-контекст инжектится напрямую.

**Почему**:
- Для 4 полей Clean Architecture — **оверинжиниринг**.
- MediatR добавляет indirection: «кто вызывает handler?» → «найди регистрацию» → «найди handler».
- EF Core — это **уже** абстракция над БД. Оборачивать `DbContext` в репозиторий — антипаттерн.

**Цена**: если проект вырастет до 20+ эндпоинтов — рефакторим **по факту**, а не заранее.

---

## Trade-offs / "Why not X"

| Альтернатива | Почему отказались |
|---|---|
| **Hangfire / Quartz.NET** | Дают cron/retry из коробки, но **скрывают механику**. Цель проекта — показать, что я понимаю, как работает очередь под капотом. |
| **RabbitMQ / Kafka** | +1 компонент в ops, оверкилл для десятков писем в минуту. ADR-001. |
| **MediatR / CQRS** | Оверинжиниринг для 4 полей. ADR-005. |
| **`IHostedService` vs `BackgroundService`** | `BackgroundService` — для долгоживущих задач (`ExecuteAsync`). `IHostedService` — для коротких операций (warmup, миграции). |
| **gRPC вместо REST** | Нет внешних потребителей; REST + JSON проще отлаживать (curl, Postman). |
| **`SaveChanges` vs `ExecuteUpdate`** | `ExecuteUpdate` для bulk-операций (claim, retry, recovery) — 1 SQL вместо 2. `SaveChanges` — для единичных изменений с трекингом. |
| **`DateTime` vs `DateTimeOffset`** | `DateTime` в UTC — достаточно для SMTP. `DateTimeOffset` — если хранить часовой пояс получателя. |
| **`SmtpClient` из BCL** | Устарел, не поддерживает XOAUTH2 для Gmail. MailKit — де-факто стандарт. |
| **Секреты в `appsettings.json`** | В репозитории — только плейсхолдеры. Реальные значения — через env. Для прода — Vault / AWS Secrets Manager. |

---

## Threat model (STRIDE-lite)

| Угроза | Митигация | Статус |
|---|---|---|
| **Spoofing** | API без auth. Для прода — JWT/OAuth2 + привязка писем к владельцу. | ❌ TODO |
| **Tampering** | Antiforgery token (Razor Pages). HTTPS в prod (HSTS). | ✅ / ⚠️ |
| **Repudiation** | Structured logs с `Id`, `To`, `Status`, `AttemptCount`. Correlation ID — TODO. | ⚠️ |
| **Information disclosure** | Секреты через env (не в git). `ErrorMessage` обрезается до 1000 символов. | ✅ |
| **DoS** | Rate limiting — TODO. Batch size ограничен (10). Partial index не даёт расти lookup'у. | ❌ TODO |
| **Elevation of privilege** | Нет auth → нет разграничения. Для прода — RBAC. | ❌ TODO |
| **Replay** | `IdempotencyKey` + уникальный индекс → дубль отклоняется. | ✅ |

---

## Operability / Runbook

### Что мониторить в проде

| Метрика | Алерт | Почему |
|---|---|---|
| `emails_deadletter_total` | `> 0` за 5 минут | Письма исчерпали retry, нужен человек |
| `emails_stuck_in_sending_total` | `> 0` за 10 минут | Recovery не работает |
| `worker_cycle_duration_seconds` | `> interval` (30 сек) | Воркер не успевает за один цикл |
| `emails_pending_total` | резкий рост | SMTP недоступен, письма копятся |

### Как отреагировать на инцидент

**1. Письма не отправляются, в логах `Username and Password not accepted`:**

```bash
docker compose exec worker printenv Smtp__Password
# Сверить с паролем приложения Gmail. Если не совпадает — обновить в docker-compose.yml.
docker compose up --build -d worker
2. Письма в DeadLetter:

bash
docker compose exec postgres psql -U postgres -d emails -c \
  "SELECT \"Id\", \"To\", \"AttemptCount\", \"ErrorMessage\", \"UpdatedAt\" FROM \"Emails\" WHERE \"Status\" = 'DeadLetter' ORDER BY \"UpdatedAt\" DESC LIMIT 10;"

# После починки (например, SMTP-креды) — вернуть в оборот
docker compose exec postgres psql -U postgres -d emails -c \
  "UPDATE \"Emails\" SET \"Status\" = 'Pending', \"AttemptCount\" = 0, \"AvailableAt\" = now(), \"LockedUntil\" = NULL, \"ErrorMessage\" = NULL WHERE \"Status\" = 'DeadLetter';"
3. Письма «застряли» в Sending:

Recovery должен вернуть их сам через 5 минут. Если не возвращает — проверить логи:

bash
docker compose logs --tail=100 worker | grep -i "recover"
Проверить partial index IX_Emails_Sending_LockedUntil:

bash
docker compose exec postgres psql -U postgres -d emails -c "\d \"Emails\""
4. Письмо ушло дважды (at-least-once):

Это ожидаемое поведение при сбое. Воркер отправил, но упал до UPDATE Status = 'Sent'. Recovery вернул в Pending, письмо ушло снова. Если критично — идемпотентность на стороне получателя (например, Message-ID).

Ручная проверка БД
bash
docker compose exec postgres psql -U postgres -d emails
sql
-- Очередь
SELECT "Status", COUNT(*) FROM "Emails" GROUP BY "Status";

-- Письма, готовые к отправке прямо сейчас
SELECT "Id", "To", "AvailableAt" FROM "Emails"
WHERE "Status" = 'Pending' AND "AvailableAt" <= now()
ORDER BY "AvailableAt" LIMIT 10;

-- Застрявшие (должны быть 0, если recovery работает)
SELECT "Id", "To", "LockedUntil" FROM "Emails"
WHERE "Status" = 'Sending' AND "LockedUntil" < now();
Testing strategy
Пирамида
text
        ┌─────────────┐
        │  Manual     │  ← рекрутер запускает docker compose, тыкает форму
        ├─────────────┤
        │ Integration │  ← Testcontainers: claim, lease, recovery, unique index
        ├─────────────┤
        │   Unit      │  ← EmailRetryPolicy: backoff, dead-letter, границы
        └─────────────┘
Что покрыто
Уровень	Что	Файл
Unit	EmailRetryPolicy.Decide: backoff (4^n * 30), dead-letter после MaxAttempts, джиттер, границы	EmailRetryPolicyTests.cs
Unit	Контракт IEmailSender (успех / исключение)	EmailWorkerSendTests.cs
Integration	Claim не берёт будущие письма (AvailableAt > now)	ClaimPatternTests.cs
Integration	Claim ставит Status = Sending + LockedUntil ≈ now + 5m	ClaimPatternTests.cs
Integration	Claim не берёт уже занятые письма (lease активен)	ClaimPatternTests.cs
Integration	Recovery возвращает протухшие Sending в Pending	ClaimPatternTests.cs
Integration	IdempotencyKey уникален (23505 на дубль)	ClaimPatternTests.cs
Что не покрыто (known gaps)
SMTP-интеграция — тесты не ходят в реальный Gmail. IEmailSender мокается в unit. Для полного покрытия — MailHog/Papercut в Testcontainers.

Razor Pages — OnPostAsync (идемпотентность в форме) не покрыт тестами. Можно добавить WebApplicationFactory + HttpClient.

Docker Compose — не тестируется. docker compose up проверяется вручную.

Concurrency — SKIP LOCKED проверяется integration-тестом с одним воркером. Реальная гонка двух воркеров — не покрыта.

Как запустить
bash
# Все тесты
dotnet test

# Только unit (быстро, без Docker)
dotnet test --filter "FullyQualifiedName~EmailRetryPolicyTests|FullyQualifiedName~EmailWorkerSendTests"

# Только integration (нужен запущенный Docker)
dotnet test --filter "FullyQualifiedName~ClaimPatternTests"
Performance
Оценка пропускной способности
Параметр	Значение	Комментарий
Интервал опроса	30 сек	Настраивается Worker__IntervalSeconds
Batch size	10 писем	Настраивается Worker__BatchSize
Пропускная способность (1 воркер)	~1200 писем/час	При полной загрузке
Лимит Gmail	~50 писем/мин на аккаунт	SMTP-квота — узкое место, не БД
С --scale worker=3	~3600 писем/час (линейно)	Упирается в Gmail-квоту
Почему partial index важен
IX_Emails_Pending_Available индексирует только Pending. Когда в таблице 1M Sent и 100 Pending:

Обычный индекс — 1M строк, ~50 MB.

Partial index — 100 строк, ~4 KB.

Lookup за Pending — микросекунды независимо от общего объёма. Стандартная техника для job queue.

Что бы я сделал в проде (честный список)
Область	Что	Почему
Observability	OpenTelemetry вместо ILogger-only	Трейсинг через SMTP-вызовы, метрики в Prometheus/Grafana
История попыток	Отдельная таблица EmailAttempts	AttemptCount — счётчик; история — для дебага и аудита
Брокер	SQS / Service Bus при >1000 писем/сек	PostgreSQL-очередь упирается в write-нагрузку
Секреты	Vault / AWS Secrets Manager	env-переменные видны в docker inspect
Auth	JWT + привязка писем к пользователю	Сейчас любой может отправить письмо любому
Rate limiting	AddRateLimiter на /api/emails	DoS / abuse
HTTPS	Reverse-proxy (nginx/traefik) + Let's Encrypt	Сейчас HTTP, в prod — обязателен TLS
CI/CD	GitHub Actions: build + test + push в GHCR	Сейчас образы собираются локально
Алерты	Grafana + Alertmanager на dead-letter rate	Инцидент должен будить дежурного
Idempotency на получателе	Message-ID в заголовке	При at-least-once дубли можно отфильтровать
Требования и запуск
Требования
Docker Desktop (с Docker Compose v2)

(Опционально) .NET 11 SDK + Visual Studio 2026 для локальной отладки

Запуск одной командой
bash
docker compose up --build -d
После старта:

Веб-форма: http://localhost:8080

REST API: POST http://localhost:8080/api/emails

PostgreSQL: localhost:5432 (postgres / postgres, база emails)

Проверить:

bash
docker compose ps
docker compose logs -f worker
Масштабирование воркера
bash
docker compose up --scale worker=3
Работает благодаря FOR UPDATE SKIP LOCKED: каждый воркер забирает свою пачку, дублей нет. Проверить:

bash
docker compose logs -f worker | grep "Claimed"
docker compose exec postgres psql -U postgres -d emails -c \
  "SELECT COUNT(*) FROM \"Emails\" WHERE \"Status\" = 'Sent';"
Остановка
bash
docker compose down       # данные БД сохраняются в томе
docker compose down -v    # данные БД удаляются
Конфигурация
Все настройки — через переменные окружения в docker-compose.yml (переопределяют appsettings.json).

Переменная	По умолчанию	Описание
ConnectionStrings__DefaultConnection	Host=postgres;Database=emails;Username=postgres;Password=postgres	Строка подключения к PostgreSQL
Worker__IntervalSeconds	30	Интервал опроса БД воркером (сек)
Worker__BatchSize	10	Сколько писем забирать за один claim
Worker__RecoveryEveryCycles	10	Как часто запускать recovery (раз в N циклов)
Smtp__Host	smtp.gmail.com	SMTP-сервер
Smtp__Port	587	Порт (587 → StartTls, 465 → SslOnConnect)
Smtp__User	—	Логин Gmail
Smtp__Password	—	Пароль приложения Gmail (16 символов)
Smtp__From	= Smtp__User	Адрес отправителя
Настройка Gmail
Обычный пароль от аккаунта не подойдёт — Gmail требует «пароль приложения»:

Включите двухэтапную аутентификацию: https://myaccount.google.com/security

Создайте пароль приложения: https://myaccount.google.com/apppasswords

Скопируйте 16-символьный пароль (без пробелов) в Smtp__Password.

Использование
Веб-форма
Откройте http://localhost:8080, заполните поля. Форма защищена:

Antiforgery — CSRF.

IdempotencyKey (GUID в hidden-поле) — повторный POST (F5, double-click) не создаёт дубль.

REST API
bash
curl -X POST http://localhost:8080/api/emails \
  -H "Content-Type: application/json" \
  -d '{
    "to": "user@example.com",
    "subject": "Привет",
    "body": "Тестовое письмо",
    "scheduledAt": "2026-12-08T10:00:00Z",
    "idempotencyKey": "11111111-1111-1111-1111-111111111111"
  }'
Код	Значение
201 Created	Письмо создано
200 OK	Письмо с таким idempotencyKey уже существует
400 Bad Request	Ошибка валидации
409 Conflict	Гонка: параллельный запрос уже создал запись
Структура проекта
text
DeferredEmailService/
├── .dockerignore
├── .gitignore
├── Dockerfile.Api
├── Dockerfile.Worker
├── DeferredEmailService.sln
├── docker-compose.yml
├── README.md
└── src/
    ├── DeferredEmailService.Shared/
    │   ├── Data/EmailDbContext.cs
    │   ├── Migrations/
    │   └── Models/EmailMessage.cs
    ├── DeferredEmailService.Api/
    │   ├── Pages/Index.cshtml(.cs)
    │   ├── Program.cs
    │   └── appsettings.json
    ├── DeferredEmailService.Worker/
    │   ├── Data/EmailClaimQuery.cs
    │   ├── Services/SmtpEmailSender.cs
    │   ├── EmailRetryPolicy.cs
    │   ├── EmailWorker.cs
    │   └── Program.cs
    └── DeferredEmailService.Tests/
        ├── EmailRetryPolicyTests.cs
        ├── EmailWorkerSendTests.cs
        ├── ClaimPatternTests.cs
        └── PostgresFixture.cs
Лицензия
MIT. См. LICENSE.