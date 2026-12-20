# MultiTenantSaas — Real NuGet Consumer Demo Suite

Three **standalone, independently runnable** ASP.NET Core 10 web applications consuming **only** the immutable **`1.0.2-demo.1` NuGet packages** from `demos/local-feed/` (zero `<ProjectReference>` links to `src/` and zero cross-demo references).

## Applications & Ports

| App | URL | Domain | Key Capabilities |
|---|---|---|---|
| **Demo.ControlPlane.Web** | `http://localhost:5100` | SaaS Operator Portal | Provisioning, backend-driven 8-state lifecycle, optimistic `409`, tamper-evident SHA-256 audit chain + configurable `IAuditHeadAnchorProvider`, HMAC-SHA256 invalidation outbox with replay protection, hardened break-glass bypass, RBAC switcher |
| **Demo.Crm.Web (PulseCRM)** | `http://localhost:5200` | Revenue CRM | Accounts & Deals CRUD, soft-delete blind-spot proof, `ExecuteUpdateForTenantAsync`, cache quotas, tenant-keyed rate limiting, bounded-cardinality telemetry, CSPRNG HS256 JWT issuer, live Security Lab |
| **Demo.Inventory.Web (StockFlow)** | `http://localhost:5300` | Warehouse Operations | Warehouses/Products/StockMovements/RestockOrders, `ExecuteUpdateForTenantAsync` + `ExecuteDeleteForTenantAsync`, crash-safe durable `TenantWorkItem<T>` jobs with `UNIQUE(TenantId, IdempotencyKey)`, 7-outcome fan-out, restart recovery |

## Clean-Machine Quick Start

### Prerequisites
- .NET 10 SDK (`dotnet --version` >= `10.0`)
- Windows PowerShell 5.1+ (for `start-demos.ps1` and verification scripts)
- *(Optional, for Level 2 DB-level RLS verification only)*: SQL Server LocalDB (`MSSQLLocalDB`)

### 1. Build All Demo Projects
```powershell
dotnet build C:\Projects\MultiTenantSaas\demos\Demo.ControlPlane.Web\Demo.ControlPlane.Web.csproj
dotnet build C:\Projects\MultiTenantSaas\demos\Demo.Crm.Web\Demo.Crm.Web.csproj
dotnet build C:\Projects\MultiTenantSaas\demos\Demo.Inventory.Web\Demo.Inventory.Web.csproj
```

### 2. Launch All 3 Independent Processes Together
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File C:\Projects\MultiTenantSaas\demos\start-demos.ps1 -NoBuild
```
`start-demos.ps1`:
- Checks port availability (`5100`, `5200`, `5300`).
- Generates **one ephemeral CSPRNG shared HMAC secret** passed securely via env vars to all 3 processes (each app keeps its own independent CSPRNG JWT signing key!).
- Starts all 3 apps in `Development` mode (demo JWT issuer returns `404` outside `Development`).
- Waits for `/health` readiness on all 3 ports and supports graceful shutdown on `Ctrl+C`.

## Running Automated Verification Suites
```powershell
# Gate 1 — Package integrity & SHA-256 recheck (read-only)
powershell -NoProfile -ExecutionPolicy Bypass -File demos\scripts\verify-package-integrity.ps1

# Gate 2 — NuGet Consumer Conformance Suite (includes MT001–MT004 negative builds + SQL Server LocalDB RLS)
dotnet test demos\ConsumerConformanceTests\ConsumerConformanceTests.csproj

# Gate 3 — Control Plane Tests
dotnet test demos\Demo.ControlPlane.Tests\Demo.ControlPlane.Tests.csproj

# Gate 4 — PulseCRM Tests
dotnet test demos\Demo.Crm.Tests\Demo.Crm.Tests.csproj

# Gate 5 — StockFlow Tests
dotnet test demos\Demo.Inventory.Tests\Demo.Inventory.Tests.csproj

# Gate 6 — Real 3-Process Cross-Application E2E (Scenarios A–E)
powershell -NoProfile -ExecutionPolicy Bypass -File demos\scripts\verify-gate6-e2e.ps1
```

## SQL Server RLS (Separately Gated Verification Level)
- **Level 1 (SQLite):** Proves package-enforced **application-level** tenant isolation (EF Core 10 Named Query Filters, `SaveChangesInterceptor`, bulk wrappers, immutable `DbContext` binding). SQLite **cannot** prove database-level RLS.
- **Level 2 (SQL Server LocalDB):** Verified independently in `ConsumerConformanceTests` and `MultiTenantSaas.IsolationTests` using `SqlServerRlsPolicyGenerator` (`CREATE SECURITY POLICY`, `SESSION_CONTEXT(N'tenant_id')` `@read_only = 1`, non-`db_owner` role, blocked raw SQL writes, and `Max Pool Size=1` pool-reuse reset).

## Troubleshooting
- **Port already in use:** Stop prior processes listening on `5100`, `5200`, or `5300` before running `start-demos.ps1`.
- **`/demo/auth/token` returns `404`:** Ensure `ASPNETCORE_ENVIRONMENT=Development` is set (`start-demos.ps1` sets this automatically).
- **Reset demo data:** Stop the apps and delete `*.db`, `*.db-wal`, `*.db-shm`, and `audit-anchor.json` inside each `Demo.*.Web\` folder; they re-seed cleanly on next start.
- **NuGet restore fails offline:** All `MultiTenantSaas.*` packages restore from `./local-feed`; external Microsoft/xUnit packages require `nuget.org` or a populated local NuGet cache.

## Verification Report
See [FINAL-VERIFICATION.md](FINAL-VERIFICATION.md) for exact test counts, SHA-256 hashes, bugs caught across Gates 1–6, demo-only vs production requirements, and known limitations.
