# MicroFarmManager Backend

> **The `commerce` branch** is a separate copy with its own database, server and address. Open its pull requests into `commerce`, never `main`. See [docs/commerce-setup.md](docs/commerce-setup.md).

Production backend for **Microgreens OS** — the operating system for microgreens vertical farms.
Orders drive crop plans, crop plans drive daily tasks, and harvest data drives pricing, inventory, and traceability.

## Architecture

A **modular monolith** on ASP.NET Core 9 and PostgreSQL (aligned directly with the Supabase schema). Modules are clean domain boundaries inside one deployable backend.

```text
src/
  MicroFarmManager.Domain/          Pure domain model + reverse-scheduling engine (zero dependencies)
  MicroFarmManager.Application/     Use cases, planning orchestration, and data provider interfaces
  MicroFarmManager.Infrastructure/  EF Core persistence, Supabase PostgreSQL enum mappings, tenant isolation,
                                    realtime over LISTEN/NOTIFY, operational alert checks
  MicroFarmManager.Api/             ASP.NET Core minimal API + OpenAPI + JWT tenant claims authentication;
                                    hosts the background jobs
tests/
  MicroFarmManager.Domain.Tests/    Scheduling engine unit tests
  MicroFarmManager.Api.Tests/       API endpoint, validation, integration, and enum parsing tests
```

---

## Implemented API Surface (`/api/v1`)

### 1. Catalog & Recipes
- `GET /api/v1/reference/enums`: PostgreSQL enum values (tray sizes, mediums, statuses, categories).
- `GET /api/v1/crops`: Active crops and botanical names.
- `GET /api/v1/varieties?cropId=`: Crop cultivars, SKU codes, and seeds per gram.
- `GET /api/v1/recipes`: Growing recipes with soak, blackout, light, and yield profiles.

### 2. Customers & Accounts
- `GET /api/v1/customers`: List customers with type, search, and active filters.
- `GET /api/v1/customers/{id}`: Detailed customer profile.
- `POST /api/v1/customers`: Create customer with payment terms and delivery instructions.
- `PATCH /api/v1/customers/{id}`: Partial update.
- `DELETE /api/v1/customers/{id}`: Soft delete.
- `GET /api/v1/customers/list`: A brand's customers with what each one bought and owes, groups, search by phone in any format, and paging.
- `GET /api/v1/customers/{id}/page`: One customer with their numbers, unpaid orders, notes, history and offers answer.
- `POST /api/v1/customers/{id}/notes`, `PATCH /api/v1/customers/{id}/notes/{noteId}`: Add a team note, or remove it and put it back.
- `PUT /api/v1/customers/{id}/offers`: Record whether they agreed to get offers on WhatsApp, and how.
- `GET|POST /api/v1/customers/downloads`: Rows for a customer file, with a record of who took it. Needs `customers:export`.
- `GET /api/v1/customers/offers`, `POST …/offers/refresh`: The brand's WhatsApp messages and what was sent, and asking Meta which messages are approved.
- `POST /api/v1/customers/offers/messages`: Send a new message to Meta for approval.
- `POST /api/v1/customers/offers/check`: How many of a group would get an offer, who is left out and why, and what Meta charges. Sends nothing.
- `POST /api/v1/customers/offers/tests`, `POST /api/v1/customers/offers`: Send a message to one phone, or to everyone in a group who agreed. Need `customers:message`.
- `GET /api/v1/customers/offers/{id}`, `GET …/{id}/people`, `POST …/{id}/stop`, `POST …/{id}/again`: How an offer went, stopping it, and trying again for the ones it can still reach.

### 3. Sales Orders
- `GET /api/v1/orders`: Search and filter orders by status, customer, date range.
- `GET /api/v1/orders/{id}`: Order detail with order lines and fulfillment state.
- `POST /api/v1/orders`: Atomic sales order creation with validated line items.
- `POST /api/v1/orders/{id}/status`: Lifecycle transitions (`draft` -> `confirmed` -> `in_preparation` -> `packed` -> `out_for_delivery` -> `delivered`).
- `POST /api/v1/orders/{id}/cancel`: Cancellation guard.

### 4. Production Planning & Batches
- `GET /api/v1/planning/live-preview`: Reverse-schedules batch proposals from live customer order demand and active recipes.
- `POST /api/v1/planning/commit`: Commits proposals into database `batches` and maps order line demand.
- `GET /api/v1/batches`: Filter active batches by status (`planned`, `soaking`, `germinating`, `growing`, `harvesting`, `completed`).
- `GET /api/v1/batches/{id}`: Batch detail with timeline and yields.
- `POST /api/v1/batches`: Manual batch scheduling.

### 5. Daily Tasks & Operations
- `GET /api/v1/tasks`: Daily and upcoming work.
- `GET /api/v1/tasks/seed-prep`: Seed preparation requirements for the tasks that need it.
- `POST /api/v1/tasks`: Schedule operational floor tasks.
- `POST /api/v1/tasks/{id}/complete`: Record task completion and actual yields.
- `POST /api/v1/tasks/{id}/reschedule`: Update task due date and scheduled window.

### 6. Harvest & Allocations
- `POST /api/v1/harvest/log`: Log batch harvest with gross yield, cull waste, net yield, quality grade, and lot tracking.
- `GET /api/v1/harvest/logs`: Audit trail of harvests.
- `POST /api/v1/harvest/allocate`: Allocate packaged stock to customer order lines, auto-advancing order fulfillment status.
- `GET /api/v1/harvest/allocations`: List line fulfillments.

### 7. Inventory & Seed Lots
- `GET /api/v1/inventory/items`: Unified inventory response combining consumables and seed lots for frontend shelves.
- `GET /api/v1/inventory/consumables`: Substrate, packaging, nutrient, sanitation catalog.
- `GET /api/v1/inventory/seed-lots`: Seed lot tracking with germination and purity metrics.
- `POST /api/v1/inventory/adjust`: Double-entry stock adjustment against `inventory_balances` and `inventory_transactions`.
- `GET /api/v1/inventory/transactions`: Immutable audit ledger.

---

## Getting Started

### Local Development via Docker Compose

```bash
docker compose up --build
```
This starts PostgreSQL and the ASP.NET Core API on port `8080`, which also runs the background jobs.

### Running with .NET 9 CLI

```bash
dotnet restore MicroFarmManager.sln
dotnet build MicroFarmManager.sln
dotnet test MicroFarmManager.sln
dotnet run --project src/MicroFarmManager.Api
```

Health check endpoint: `GET /health` (verifies live database connectivity).
In Development, Swagger UI is at `/swagger` and the OpenAPI document is `GET /openapi/v1.json`.

Production settings, password rotation and token issuer rules: [docs/operations.md](docs/operations.md).
