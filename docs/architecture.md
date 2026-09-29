# Architecture

## Shape

A modular monolith: one deployable backend with hard internal module
boundaries. Modules communicate through application services, never by
reaching into each other's tables. A module is extracted into its own service
only when a measured scaling or isolation need appears.

```text
MicroFarmManager.Api  ->  Application  ->  Domain
         |                    ^
         v                    |
   Infrastructure  -----------+
```

- **Domain** is pure: no EF, no ASP.NET, no clock, no I/O. It holds the crop
  model and the scheduling engine, and it is the part worth unit testing hard.
- **Application** holds use cases and abstractions such as `ITenantContext` and
  `IPlanningDataProvider`.
- **Infrastructure** implements those abstractions with EF Core and PostgreSQL.
- **Api** is a thin HTTP surface: minimal APIs, DTOs, OpenAPI. It also hosts
  scheduled work (operational alerts today; plan refresh, task generation,
  subscription cutoffs and reminders later) as background services. These move
  to a separate Worker deployable only when that need is measured.

## Realtime

Any process publishes an event with `pg_notify` on the `mfm_realtime` channel.
Each API instance holds one connection that `LISTEN`s on that channel and
forwards events to its connected `/api/v1/realtime/stream` clients of the same
organization. The listener needs a session-level connection: Supabase's
transaction pooler (port 6543) does not deliver notifications. Delivery is
best-effort: events raised while the listener is reconnecting are not replayed,
so the database stays the source of truth.

## Scheduling engine

`ProductionPlanner.Plan` is a pure function:

```text
dated demand + recipe versions + policy + existing supply + capacity
  => pooled groups, tray equivalents, whole trays, dates, tasks, warnings
```

Rules it encodes:

1. **Pooling.** Demand is grouped by variety and fulfillment form, then by
   harvest date within the pooling window. Two chefs ordering the same variety
   for the same day become one production group.
2. **Buffer before conversion.** The safety buffer is applied to grams first,
   then grams are converted to trays. Buffering after rounding hides the real
   requirement.
3. **Two units, deliberately.** `TrayEquivalents` is planning truth (fractional,
   4 dp). `PhysicalTrays` is execution truth (whole trays, rounded up). Surplus
   is reported rather than hidden.
4. **Backwards dates.** `sow = harvest - daysToHarvest`, `lightsOn = sow +
   blackoutDays`, `soakStart = sowTime - soakHours`.
5. **Warnings, not silent failure.** Missing recipes, non-positive yields, past
   start dates, capacity conflicts and shortfalls all surface as warnings, and
   any of them flips `RequiresApproval`.
6. **Recipe versions are immutable.** Plans reference a version, so historical
   calculations stay reproducible when a grower tunes a recipe.

## Tenancy

Every tenant-owned table carries `FarmId`, and EF global query filters bind it
to the scoped `ITenantContext`. Tenancy is enforced in the data layer so a
forgotten `where` clause in a handler cannot leak another farm's data.

## Time

Farms schedule in local wall-clock time; the system stores UTC. `PlannedTask`
carries farm-local times, and persistence converts using the farm's IANA time
zone. Dates without a time of day use `DateOnly`.

## Money and rounding

All quantities and money use `decimal`, never `double`. Rounding is explicit
and `MidpointRounding.AwayFromZero`.

## Next steps

1. `EfPlanningDataProvider` so plans can be generated from stored orders.
2. Orders and standing orders, including recurrence materialization.
3. Plan persistence with versioning, plus commit and approval transitions.
4. Harvest allocation (the many-to-many bridge between batches and order lines).
5. Auth, farm membership and roles.
6. EF migrations and a seeded demo farm.
