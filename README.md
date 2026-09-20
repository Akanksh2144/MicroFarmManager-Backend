# MicroFarmManager Backend

Backend for **Microgreens OS** — the operating system for microgreens farms.
Orders drive crop plans, crop plans drive daily tasks, and harvest data drives
pricing and profitability.

## Architecture

A **modular monolith** on ASP.NET Core and PostgreSQL. Modules are code
boundaries inside one deployable backend; services are extracted only when
measured scaling or failure isolation justifies it.

```text
src/
  MicroFarmManager.Domain/          Pure domain model + reverse-scheduling engine (no dependencies)
  MicroFarmManager.Application/     Use cases, abstractions, orchestration
  MicroFarmManager.Infrastructure/  EF Core, PostgreSQL, tenancy
  MicroFarmManager.Api/             ASP.NET Core minimal API + OpenAPI
  MicroFarmManager.Worker/          Background jobs (plans, tasks, cutoffs, messaging)
tests/
  MicroFarmManager.Domain.Tests/    Scheduling engine unit tests
```

### Planned modules

1. Identity and tenancy
2. Catalog and recipes
3. Customers and orders
4. Planning (reverse scheduling)
5. Production execution
6. Harvest and fulfillment
7. Subscriptions
8. Inventory and costing
9. Integrations and messaging

## Getting started

```bash
docker compose up -d postgres
dotnet restore MicroFarmManager.sln
dotnet build MicroFarmManager.sln
dotnet test MicroFarmManager.sln
dotnet run --project src/MicroFarmManager.Api
```

Requires the .NET 9 SDK.

## Status

Initial scaffold. The reverse-scheduling engine is implemented and unit tested;
persistence, orders, harvest allocation, and subscriptions follow.
