# AetherSalon

A salon point-of-sale and management desktop app for hair salons, beauty parlours, barbershops and spas, built with .NET 8 and WPF.
It covers booking, checkout, client records, staff pay, stock, purchasing, marketing, reporting and the end-of-day cash up. It works
offline first: the till keeps trading without internet and syncs with other branches when the connection returns.

## Features

| Area | What you get |
|---|---|
| **Dashboard** | Each role gets its own home screen. Owners and managers see business KPIs. The front desk sees today's arrivals and the waitlist. Stylists see their own column, sales, commission and tips. |
| **Calendar** | Day and week views with one column per staff member and drag-to-reschedule. A service can include processing time, during which the stylist can take another booking. Recurring bookings, a walk-in queue with a waitlist, status tracking (booked → checked in → in service → done) and no-show handling. |
| **Checkout (POS)** | A ticket can be opened from an appointment or as a walk-up sale. Supports services, retail, gift cards, packages and memberships. Line and ticket discounts, promo codes, tips split by any of four rules, and split payments (cash, card, wallet, transfer, gift card, loyalty points). Also voids and full refunds (every side effect is reversed), a printed or PDF receipt, and sharing the receipt on WhatsApp. |
| **Clients (CRM)** | Client profiles with visit history, colour formulas (with copy-from-last), before and after photos, notes, allergies, linked household members, a wallet (packages, gift cards, membership) and loyalty points. Segments such as VIP, lapsed and new. |
| **Team** | Staff profiles, working hours, PIN and Windows Hello sign-in, and a time clock. Performance metrics: utilisation, rebook rate and retail attach. Commission plans can be flat, tiered or set per category, with assistant splits. Pay runs work through preview → finalise. |
| **Services** | Service menu with categories, durations (active, processing and buffer time) and pricing. Back-bar product recipes give a live cost per service and its margin. |
| **Inventory** | Separate retail and back-bar stock. Back-bar products are deducted automatically when a service is sold. Also stock adjustments, stock takes, a movement history and reorder suggestions. |
| **Purchasing** | Suppliers and purchase orders (draft → sent → received). Goods received notes (GRNs) handle partial deliveries and spread freight across items into landed cost. |
| **Marketing** | Win-back campaigns by SMS or WhatsApp, service packages, memberships with renewals, gift cards and promotions. |
| **Reports** | A report catalogue plus a visual report builder (columns, filters, grouping, totals and a chart). Reports can be saved, and exported to Excel, PDF or CSV. |
| **Cash up** | Daily close: takings by payment type, a count of each note and coin, expected vs counted cash, and variance with notes. Also petty-cash expenses and a history of past closes. |
| **Settings** | Business and branch details, theme (light, dark or system) with a brand colour, tax and tips, loyalty, calendar rules, a receipt designer with live preview, message templates, a roles and permissions editor, database and backup, the messaging gateway, sync, and the audit log. |

Security features:
- PIN sign-in, hashed with PBKDF2, with a lockout after 5 failed attempts.
- Optional Windows Hello sign-in.
- Granular role-based permissions.
- Auto-lock after inactivity. It never locks in the middle of a sale. Press **Ctrl+Shift+L** to lock straight away.
- An audit trail of sensitive actions.

## Screenshots

| | |
|---|---|
| ![Dashboard](docs/screenshots/03-dashboard.png) **Dashboard**, one per role | ![Calendar](docs/screenshots/04-calendar.png) **Calendar** with live waitlist |
| ![Checkout](docs/screenshots/05-checkout.png) **Checkout** opened from an appointment | ![Clients](docs/screenshots/06-clients.png) **Client profile** with allergy alert |
| ![Team performance](docs/screenshots/09-team-performance.png) **Team performance** | ![Services](docs/screenshots/10-services.png) **Services** with product cost and margin |
| ![Inventory](docs/screenshots/11-inventory.png) **Inventory**, retail and back-bar | ![Reorder](docs/screenshots/12-inventory-reorder.png) **Reorder suggestions** |
| ![Purchasing](docs/screenshots/13-purchasing.png) **Purchase orders** | ![Memberships](docs/screenshots/15-marketing-memberships.png) **Memberships** |
| ![Reports](docs/screenshots/16-reports.png) **Reports** with chart and export | ![Cash up](docs/screenshots/17-cash-up.png) **Cash up** |
| ![Receipt designer](docs/screenshots/20-settings-receipts.png) **Receipt designer**, live preview | ![Roles](docs/screenshots/21-settings-roles.png) **Roles & permissions** |
| ![Dark dashboard](docs/screenshots/22-dark-dashboard.png) **Dark theme** | ![Dark checkout](docs/screenshots/24-dark-checkout.png) **Dark theme**, checkout |

More in [docs/screenshots](docs/screenshots). These were captured from the real app running the demo data. They were rendered without the Windows system fonts: text uses a Segoe UI stand-in and icons use Microsoft's open-source Fluent System Icons. On Windows, type and icons look slightly crisper.

## Getting started

Requirements: Windows 10 (version 2004) or later and the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```bash
dotnet run --project src/AetherSalon.Desktop
```

The first time it runs, AetherSalon creates a local SQLite database at `%LOCALAPPDATA%\AetherSalon\aethersalon.db`. It fills it with a demo salon: 60 days of booking and sales history, today's appointments, clients, stock and suppliers. That way every screen has data to show.

### Demo sign-ins

| Staff | Role | PIN |
|---|---|---|
| Ava Laurent | Owner (full access) | `1111` |
| Marcus Chen | Manager | `2222` |
| Sofia Reyes | Receptionist | `3333` |
| Priya Nair | Senior Stylist | `4444` |
| Jordan Blake | Stylist (barber) | `5555` |
| Mia Thompson | Stylist | `6666` |
| Leo Park | Assistant | `7777` |
| Elena Rossi | Stylist (spa) | `8888` |

Sign in as different people to see how the dashboard, menu and allowed actions change with the role.

### Tests

```bash
dotnet test tests/AetherSalon.Tests
```

The tests run on any OS. They use the real services against an in-memory SQLite database seeded with the demo salon. They cover the money calculations (tax, discounts, tips, commission tiers, landed cost) and end-to-end workflows: booking → checkout → stock, voids, packages and gift cards, permissions, purchasing, cash up, reports, sync and settings.

## Configuration

App-level settings are read from `src/AetherSalon.Desktop/appsettings.json` and then from `%LOCALAPPDATA%\AetherSalon\appsettings.user.json`, which **Settings → Data & sync** writes for you. Changes take effect after a restart.

```json
{
  "Database":  { "Provider": "Sqlite", "ConnectionString": "", "SeedDemoData": true },
  "Messaging": { "WebhookUrl": "", "ApiKey": "" },
  "Media":     { "Root": null }
}
```

- **Database**: `Sqlite` (the default) stores data in a single local file. This is best for one till and works fully offline. `SqlServer` lets several tills share one database, for example `Server=.;Database=AetherSalon;Trusted_Connection=True;TrustServerCertificate=True`. Set `SeedDemoData` to `false` for a real install.
- **Messaging**: if `WebhookUrl` is set, outgoing SMS, WhatsApp and email messages are POSTed as JSON `{channel, to, subject, body}`, with `ApiKey` sent as a bearer token. Point it at Twilio, the WhatsApp Cloud API, SendGrid or an automation flow. If it isn't set, messages are only written to the log, and WhatsApp links open on the PC.
- **Media**: where client photos and attachments are stored. The default is next to the database.

Business settings such as tax, receipts, loyalty, theme and sync are stored in the database and edited in **Settings**.

### Multi-branch sync

Each branch runs on its own local database. Every change is recorded in an outbox. When sync is on (Settings → Data & sync), the background service does two things:
- It POSTs pending changes to `{endpoint}/sync/push`.
- It pulls changes from other branches via `{endpoint}/sync/pull?cursor=…&origin=…`.

Conflicts are resolved by `(Version, UpdatedAtUtc)`, and the last write wins. The title bar shows the sync state. The protocol is documented in [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md#offline-first-sync). This repository does not include a sync server.

## Project layout

```
src/
  AetherSalon.Domain          Entities, enums, permission catalogue — no dependencies
  AetherSalon.Application     Business services, calculations, reporting engine, settings
  AetherSalon.Infrastructure  EF Core (SQLite/SQL Server), seeding, exporters, messaging, sync
  AetherSalon.Desktop         WPF app: MVVM view models, views, themes, controls
tests/
  AetherSalon.Tests           xUnit tests over the real services
docs/
  ARCHITECTURE.md
```

See [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md) for the design.

## Roadmap

- EF Core migrations. The schema is currently created with `EnsureCreated`, so it needs migrations before the first production upgrade.
- A reference sync server (ASP.NET Core minimal API) and conflict review in the UI.
- Online booking portal and client app using the same Application layer.
- Card-terminal integrations (Stripe Terminal, Adyen, Square) and ESC/POS cash-drawer kick.
- Localisation of UI strings and right-to-left layouts.
- Installer (MSIX) with auto-update.
