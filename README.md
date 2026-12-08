# DeferredEmailService - сервис отложенной отправки email. 

### Компоненты

| Проект | Назначение |
|--------|------------|
| `DeferredEmailService.Shared` | Модель `EmailMessage`, `EmailDbContext`, миграции EF Core. Общая библиотека для Api и Worker. |
| `DeferredEmailService.Api` | Razor Pages (форма) + Minimal API (`POST /api/emails`). Валидация, запись в БД, применение миграций при старте. |
| `DeferredEmailService.Worker` | `BackgroundService`, который каждые N секунд ищет письма со статусом `Pending` и `ScheduledAt <= now`, отправляет через SMTP. |

### Статусная модель

| Статус | Значение |
|--------|----------|
| `Pending` | Письмо создано, ждёт своей даты |
| `Sending` | Воркер взял письмо в работу (защита от дублей при перезапуске) |
| `Sent` | Успешно отправлено |
| `Failed` | Ошибка отправки; текст ошибки в `ErrorMessage` |

Поля `CreatedAt` и `UpdatedAt` позволяют отслеживать историю промежуточных статусов.

## 🛠 Технологии

- **.NET 11** (C#)
- **ASP.NET Core** — Razor Pages + Minimal API
- **EF Core 11** + **Npgsql.EntityFrameworkCore.PostgreSQL** — доступ к БД
- **PostgreSQL 16** (alpine-образ)
- **MailKit** — SMTP-клиент
- **Data Protection** — хранение ключей в PostgreSQL (таблица `DataProtectionKeys`)
- **Docker + Docker Compose** — развёртывание
- **MiniValidation** — валидация модели в Minimal API

## 🚀 Быстрый старт

### Требования

- Docker Desktop
- (Опционально) .NET 11 SDK + Visual Studio 2026 для локальной отладки

### Запуск одной командой

```bash
docker compose up --build -d
