# AetherSalon architecture

## Layers

AetherSalon follows Clean Architecture. Each layer depends only on the layers inside it:

```
Desktop (WPF, MVVM)  ──►  Application  ──►  Domain
        │                     ▲
        └──► Infrastructure ──┘
```

| Project | Responsibility | Key types |
|---|---|---|
| **Domain** | Entities, enums and the permission catalogue. It has no framework dependencies. | `Entity` (GUID id, `Version`, soft delete), `BranchEntity`, `Ticket`, `Appointment`, `Client`, `Staff`, `Role`, `Permissions` |
| **Application** | All business rules: services, pure calculations, the reporting engine and settings. It uses EF Core abstractions only through `IAppDbContext`. | `CheckoutService`, `AppointmentService`, `StaffService`, `InventoryService`, `PurchasingService`, `MarketingService`, `DailyCloseService`, `ReportService`, `AdminService`, `TicketCalculator`, `CommissionCalculator`, `ReceiptRenderer`, `TemplateRenderer` |
| **Infrastructure** | Persistence on SQLite or SQL Server, demo seeding, the Excel, PDF and CSV exporters (ClosedXML, QuestPDF), messaging senders, local file storage and the sync engine. | `AppDbContext`, `AppDbContextFactory`, `DbSeeder`, `DatabaseMaintenance`, `SyncService`, `HttpSyncTransport`, `WebhookMessageSender` |
| **Desktop** | The WPF shell, view models, views, themes, custom controls and Windows integrations (printing, Windows Hello). | `ShellViewModel`, `PageViewModel`, `DialogService`, `ThemeService`, `CalendarBoard`, `ReceiptService` |

The `Application` services don't depend on WPF, so the test project runs them on Linux CI against SQLite. A future web API or online booking portal could reuse them unchanged.

## Data access

- `IAppDbContextFactory.Create()` gives each operation a short-lived `DbContext`. Services open a context, do their work, save and dispose it. The WPF layer never holds a long-lived context, which prevents the classic desktop-EF problems of stale caches and tracking leaks.
- **Ids are GUIDs**, so any till can create records offline with no collision risk when branches merge.
- **Soft delete** (`IsDeleted`) keeps history intact for reports and for sync tombstones.
- `AppDbContext.SaveChanges` stamps `CreatedAtUtc`, `UpdatedAtUtc` and `Version`. It also journals every insert, update and delete into `SyncOutbox` **in the same transaction**.
- Money is `decimal` everywhere. Rounding happens once, in `TicketCalculator`, at line level, so line totals always add up to the ticket total.
- The schema is created with `EnsureCreated`. EF Core migrations are on the roadmap.

## Checkout pipeline

`CheckoutService` owns a ticket from opening to payment:

1. **Build.** Lines come from an appointment or from a manual add. Each service line carries its staff member, and assistant splits are optional.
2. **Price.** `TicketCalculator` runs on every change:
   - It applies line discounts, then spreads any ticket discount across the discountable lines in proportion to their value.
   - It works out tax, either included in the price or added on top.
   - It produces line totals and the ticket total. Lines redeemed from a package are priced at zero.
3. **Pay.** Split tenders are allowed. Gift cards and loyalty points are validated and debited. Cash payments record the change given.
4. **Close.** In a single transaction the service:
   - posts commission (`CommissionCalculator` applies tier targets for the period)
   - splits tips with `TipDistributor`, using the configured `TipDistributionMode`
   - deducts back-bar usage and retail stock
   - earns loyalty points
   - activates any gift cards, packages or memberships that were sold
   - completes the appointment
   - writes the audit entry
5. **After the sale.** `ReceiptRenderer` turns the ticket plus `BusinessSettings` into text for thermal printers. `InvoicePdfGenerator` produces A4 invoices. Voids and refunds reverse each side effect.

## Security

- **Authentication.** Each staff member has a PIN, hashed with PBKDF2-SHA256 (120k iterations) with a per-user salt. Five failed attempts lock the account. Windows Hello is optional, through `IBiometricAuthenticator`.
- **Authorisation.** Permissions are strings of the form `Module.Action`, plus special permissions such as `Checkout.Refund` and `Staff.ViewPay`. A role stores a list of them, so adding a module needs no schema change. `ISessionContext.Has()` is checked in two places:
  - **Services enforce rules.** For example, `SaveRoleAsync` requires `Settings.Roles`. A missing permission throws `PermissionDeniedException`.
  - **View models only shape the UI.** They hide menu items, columns and buttons the user can't use.
- **System roles.** The Owner role is a system role. It always has every permission and can't be edited or deleted.
- **Audit.** `IAuditLogger` writes entries such as "who voided what", "settings changed" and "role saved" to `AuditLog`. The log is shown read-only in Settings → Audit log.
- **Auto-lock.** The shell locks after a period of inactivity but never while a sale is in progress. Ctrl+Shift+L locks at once.

## Desktop (MVVM)

- **Host.** `App.xaml.cs` builds a .NET Generic Host that provides dependency injection, configuration (`appsettings.json` plus `appsettings.user.json`), logging and hosted services. The sync loop runs as a hosted service.
- **Navigation.** `ShellViewModel` resolves page view models from DI and caches them. It calls `OnNavigatedToAsync(parameter)` and `OnNavigatedFrom()`. Views are matched to view models by implicit `DataTemplate`s in `Views/Templates.xaml`. Parameters carry context between pages, for example `Client` → Calendar to book, `CheckoutRequest` → Checkout, and `"lowstock"` → Inventory.
- **Base classes.**
  - `PageViewModel` provides `Title`, `Subtitle`, `IsBusy`, `Can(permission)` and `RunAsync(work, successToast)`. `RunAsync` turns `BusinessRuleException` into a friendly warning toast and logs anything unexpected.
  - `DialogViewModel` and `ServiceDialogViewModel` back the in-window modal dialogs. `DialogService.ShowAsync`, `ConfirmAsync`, `PromptAsync` and `AlertAsync` are all awaitable.
- **CommunityToolkit.Mvvm.** Its source generators supply `[ObservableProperty]` and `[RelayCommand]`. Code-behind is limited to view-only concerns such as DataGrid column setup.
- **Custom controls.**
  - `CalendarBoard` draws the staff × time grid. It handles drag to move or resize, and shows processing-time gaps and conflicts.
  - `Anim` attached behaviours provide fade, slide and count-up effects, all of which respect *Reduce motion*.
  - `Field` attached properties add hints, icons, Enter-to-command and the PIN `PasswordBox` binding.

### Theming

All surfaces use `DynamicResource` brushes. `ThemeService.Apply()` does three things at runtime, without a restart:
- It swaps the `Light.xaml` or `Dark.xaml` palette (System follows the Windows theme).
- It regenerates every `Brand.*` brush (hover, soft, gradient, on-brand text) from a single hex colour.
- It sets the UI scale and the reduce-motion flag.

Settings previews appearance changes live. They are reverted if you discard them or leave the page without saving.

## Reporting

`ReportService` runs a `ReportDefinition` against an `IReportDataSource`:
- **Data sources:** sales, payments, appointments, staff earnings, clients, inventory, stock movements and expenses.
- **What a definition holds:** a source plus its chosen columns, filters, grouping, sort and period.
- **Built-in reports:** these are definitions too, so users can open one in the builder, change it and save it as their own.
- **Output:** a typed tabular result. The Excel, PDF and CSV exporters, the on-screen grid, the totals row and the chart all render that same result.

## Offline-first sync

Every till is fully functional on its own database. Replication works as follows:

1. **Journal.** Every committed change adds a `SyncOutboxEntry` containing the entity type, the id, upsert or delete, a JSON payload of scalar properties and the entity version.
2. **Push.** `SyncService` batches unsent entries in groups of 200 and POSTs them to `{endpoint}/sync/push`:
   ```json
   [{ "entityType": "Ticket", "entityId": "…", "operation": "Upsert", "payloadJson": "{…}", "version": 3, "changedAtUtc": "…", "origin": "FRONTDESK-1" }]
   ```
   A batch that fails increments its attempt counter and is retried on the next cycle.
3. **Pull.** `GET {endpoint}/sync/pull?cursor={cursor}&origin={machine}` returns `{ "changes": [...], "cursor": "…" }`. The cursor is stored locally.
4. **Merge.** Incoming changes are applied with **last-writer-wins on `(Version, UpdatedAtUtc)`**. A local row that is newer is kept. Deletes become soft deletes. Applied changes are not journalled again, so they aren't echoed back to the server.
5. **Status.** `ISyncStatus` reports Disabled, Idle, Syncing, Offline or Error, along with the pending count. The title bar and the Settings → Data & sync screen show it.

The server is expected to be a simple ordered change log. It stores pushed changes and returns everything after a cursor, excluding the caller's own origin. This repository does not include a server.

## Testing

`tests/AetherSalon.Tests` builds a `TestHost` that wires the real services over an in-memory SQLite database seeded with the demo salon, using a fixed clock. The tests cover two areas:

- **Calculations:** tax inclusive and exclusive, discount allocation, rounding, tip modes, commission tiers and landed cost.
- **Workflows:**
  - PIN lockout
  - checkout side effects, voids and stock
  - role restrictions (stylists can't discount or book other columns; contact details masked)
  - double-booking rules
  - packages, gift cards and loyalty
  - GRN posting
  - daily close variance
  - reports, exports and stylist-only report scoping
  - sync merge
  - settings administration (roles, audit, branch and backups)

```bash
dotnet test tests/AetherSalon.Tests
```
