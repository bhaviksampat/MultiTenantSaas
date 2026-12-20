# MultiTenantSaas

**Plug-and-play multi-tenancy for .NET 10 — write your business app once, keep every customer's data safely separated automatically.**

[![.NET 10](https://img.shields.io/badge/.NET-10.0-512BD4)](https://dotnet.microsoft.com/)
[![Packages](https://img.shields.io/badge/NuGet%20Packages-9-0f766e)](demos/local-feed/package-manifest.json)
[![Tests](https://img.shields.io/badge/Automated%20Tests-97%2F97%20Passed-059669)](demos/FINAL-VERIFICATION.md)
[![E2E](https://img.shields.io/badge/3--Process%20E2E-Scenarios%20A--E%20Passed-059669)](demos/FINAL-VERIFICATION.md)
[![License: MIT](https://img.shields.io/badge/License-MIT-blue.svg)](#license)

---

## What Problem Does This Solve? (In Simple Words)

Imagine you build a SaaS app — a CRM, an Inventory system, a Hospital portal, or a Billing tool. Soon, **100 different companies ("tenants")** use your app at the same time.

Without a shared framework, every developer has to remember to:
- Add `.Where(x => x.TenantId == currentTenant)` to **every single database query**.
- Stamp `TenantId` on **every insert** and block sneaky updates to another company's rows.
- Stop someone from sending **Company A's login token** with **Company B's header**.
- Prefix **every cache key** so Company A never sees Company B's cached data.
- Carry the right `TenantId` into **background jobs**.
- Prevent one busy customer from **slowing down everyone else** (rate limits, cache quotas, DB pool limits).
- Pause writes when a customer's account is **Read-Only** or **Suspended**.

Miss *one* spot anywhere in the codebase, and **Company A can see Company B's private data**.

**`MultiTenantSaas` moves all of that work into reusable NuGet packages.** You simply mark which entities belong to a tenant, plug the packages into `Program.cs`, and write clean domain code.

---

## Real-World Use Cases

| Use Case | How `MultiTenantSaas` Helps |
|---|---|
| **B2B SaaS Products** (CRM, HR, Accounting, Inventory) | One codebase serves hundreds of companies safely with zero repetitive tenant filtering in business logic. |
| **Hybrid Enterprise Tiers** | Small/Starter customers share a database (`SharedDatabase`), mid-size customers get isolated schemas (`SchemaPerTenant`), and Enterprise customers get dedicated databases (`DatabasePerTenant`). |
| **Users in Multiple Companies** | A consultant belonging to both Acme and Northstar can only access the **one** tenant authorized for the current request — never both at once by mistake. |
| **Billing Grace Periods & Suspensions** | Move a tenant to `ReadOnly` (can view data, cannot edit) or `Suspended` (all access blocked with `423 Locked`) from an isolated Control Plane portal. |
| **Strict Compliance & Auditing** | Every security rejection, lifecycle change, provisioning run, and emergency break-glass access produces a hash-chained audit record. |

---

## Developer Experience (Plug and Play)

### 1. Your Domain Entity (Just Plain C#)
```csharp
public sealed class Account : ITenantMutableScoped, ISoftDeletable
{
    public Guid Id { get; set; }
    public TenantId TenantId { get; set; }   // Auto-stamped & validated by the package
    public required string Name { get; set; }
    public bool IsDeleted { get; set; }      // Separate filter from TenantFilter
}
```

### 2. Wire Up `Program.cs`
```csharp
builder.Services.AddAuthentication(JwtBearerDefaults.AuthenticationScheme)
    .AddJwtBearer(options =>
    {
        // Keep standard "tid" claim name (do not remap to WS-Fed tenantid URI)
        options.MapInboundClaims = false;
        options.TokenValidationParameters = new TokenValidationParameters { /* issuer, audience, key, lifetime */ };
    });

builder.Services
    .AddMultiTenantSaas()
    .WithResolution(r => r
        .FromJwtClaim("tid")                 // Authoritative
        .FromSubdomain("app.example.com")    // Hint
        .FromHeader("X-Tenant-Id"))          // Hint
    .WithTenantRateLimiting();

builder.Services.AddMultiTenantEfCore();
builder.Services.AddMultiTenantCaching();
builder.Services.AddDbContext<CrmDbContext>((sp, opts) =>
    opts.UseSqlServer(connectionString).UseMultiTenantSaas(sp, enableSqlServerSessionContextRls: true));

app.UseRouting();
app.UseAuthentication();   // Step 1: Always authenticate first
app.UseMultiTenantSaas();  // Steps 2–8: Resolve, check status, catch conflicts, authorize, scope
app.UseRateLimiter();
```

### 3. Your Query (No Manual Tenant Filtering!)
```csharp
// Automatically returns ONLY the active tenant's non-deleted accounts.
var accounts = await db.Accounts.AsNoTracking().ToListAsync(ct);

// Disabling SoftDeleteFilter NEVER disables TenantFilter (EF Core 10 Named Query Filters).
var withDeleted = await db.Accounts
    .IgnoreQueryFilters([TenantQueryFilterNames.SoftDeleteFilter])
    .ToListAsync(ct);
```

---

## Architecture at a Glance

### 1. Modular Package & Deployment Architecture

Notice how the **Control Plane** (managing tenants, lifecycle, and break-glass access) is cleanly separated from the **Data Plane** (your actual customer-facing apps). A compromised web API node cannot take over tenant administration.

```mermaid
flowchart TD
    subgraph DataPlane["Data Plane (Customer-Facing Apps)"]
        App["Any Domain App (CRM / Inventory / Billing)"]
        AspNet["MultiTenantSaas.AspNetCore"]
        EF["MultiTenantSaas.EntityFrameworkCore"]
        Cache["MultiTenantSaas.Caching"]
        Jobs["MultiTenantSaas.BackgroundJobs"]
        Obs["MultiTenantSaas.Observability"]
        Analyzers["MultiTenantSaas.Analyzers (Compile-Time)"]

        App --> AspNet
        App --> EF
        App --> Cache
        App --> Jobs
        App --> Obs
        App -. "Roslyn MT001-MT004" .-> Analyzers
    end

    subgraph ControlPlaneBoundary["Control Plane (Separate Deployment & Credentials)"]
        CP["MultiTenantSaas.ControlPlane"]
    end

    AspNet --> Core["MultiTenantSaas.Core"]
    EF --> Core
    Cache --> Core
    Jobs --> Core
    Obs --> Core
    CP --> Core
    CP --> EF

    Core --> Abs["MultiTenantSaas.Abstractions (Zero Dependencies)"]
```

### 2. Every HTTP Request Follows 8 Strict Security Steps

Missing, invalid, conflicting, or unauthorized requests **fail closed** — the framework never falls back to a "default tenant."

```mermaid
sequenceDiagram
    participant Client
    participant AuthN as 1. Authenticate
    participant Res as 2-3. Resolve Tenant
    participant Status as 4. Status Gate
    participant Conflict as 5. Conflict Check
    participant AuthZ as 6. Authorize
    participant App as 7. Your Domain Code
    participant DB as Database / RLS

    Client->>AuthN: HTTP Request
    AuthN->>Res: Verified Caller (or Anonymous)
    Res->>Status: Candidate Tenant + TrustLevel
    alt Missing / Malformed / Unknown
        Status-->>Client: 400 / 404 ProblemDetails (Stop)
    else Suspended / Offboarding / ReadOnly+Write
        Status-->>Client: 423 Locked / 403 Forbidden (Stop)
    end
    Status->>Conflict: Check Authoritative Identities (JWT vs API Key)
    alt Conflicting Identities
        Conflict-->>Client: 403 Forbidden + Audit Log (Stop)
    end
    Conflict->>AuthZ: Check Tenant Membership & Hint Mismatch
    alt Unauthorized or Spoofed Header
        AuthZ-->>Client: 403 Forbidden + Audit Log (Stop)
    end
    AuthZ->>App: Establish Immutable TenantContext (LIFO Scope)
    App->>DB: Named Query Filter + SaveChanges Guard + RLS
    DB-->>Client: Strictly Isolated Data
    Note over App: 8. Dispose & Restore Context in finally
```

### 3. Four Layers of Defense-in-Depth

```mermaid
flowchart LR
    L1["Layer 1: Compile-Time\nRoslyn Analyzers (MT001-MT004)\n+ NetArchTest Rules"]
    L2["Layer 2: HTTP & Cache\n8-Step Middleware, JWT Guard\nTenant-Prefixed Cache + Quotas"]
    L3["Layer 3: ORM (EF Core 10)\nNamed Query Filters\nDetached & Bulk Wrappers\nImmutable DbContext Binding"]
    L4["Layer 4: Database (SQL Server)\nRow-Level Security (RLS)\nSESSION_CONTEXT (@read_only = 1)\nNon-Owner Runtime DB Role"]

    L1 --> L2 --> L3 --> L4
```

### 4. Background Jobs (Never Guess Context from Threads)

Instead of trusting ambient `AsyncLocal` thread state, background work always travels inside an explicit, serialized `TenantWorkItem<T>` envelope. When the worker runs, it **re-checks the tenant's live status** before executing.

```mermaid
flowchart LR
    Req["HTTP Request (Tenant A)"] --> Env["Serialize TenantWorkItem<T>\n(TenantId, Version, JobId,\nCorrelationId, IdempotencyKey)"]
    Env --> DB["Durable Queue Table\nUNIQUE(TenantId, IdempotencyKey)"]
    DB --> Worker["Background Worker\n(Fresh DI Scope)"]
    Worker --> Check["Revalidate Live Tenant Status\n(Skip if Suspended / ReadOnly)"]
    Check --> Exec["Execute in Immutable Context\n+ Unique Business Ledger"]
```

### 5. Tenant Lifecycle State Machine (8 States)

Illegal transitions are blocked by `TenantLifecyclePolicy` with optimistic concurrency (`MetadataVersion`). The UI renders allowed actions directly from the backend — zero duplicated rules in JavaScript.

```mermaid
stateDiagram-v2
    [*] --> Pending
    Pending --> Provisioning
    Pending --> Failed
    Pending --> Archived

    Provisioning --> Active
    Provisioning --> Failed
    Provisioning --> Suspended

    Active --> ReadOnly
    Active --> Suspended
    Active --> Offboarding

    ReadOnly --> Active
    ReadOnly --> Suspended
    ReadOnly --> Offboarding

    Suspended --> Active
    Suspended --> ReadOnly
    Suspended --> Offboarding

    Offboarding --> Archived
    Offboarding --> Failed

    Failed --> Pending
    Failed --> Provisioning
    Failed --> Archived

    Archived --> [*]
```

---

## Real NuGet Consumer Demo Suite (`demos/`)

To prove this works as a **real NuGet package** (not internal project references), the repository includes **three independent web apps with modern UIs** consuming the frozen `1.0.2-demo.1` `.nupkg` files from `demos/local-feed/` (**0 `<ProjectReference>` links to `src/`** and **0 cross-demo references**).

```mermaid
flowchart LR
    Feed["Local NuGet Feed\ndemos/local-feed/*.nupkg\n(1.0.2-demo.1)"]
    CP["Demo.ControlPlane.Web\nhttp://localhost:5100\nOperator Portal"]
    CRM["Demo.Crm.Web (PulseCRM)\nhttp://localhost:5200\nCRM App + Security Lab"]
    INV["Demo.Inventory.Web (StockFlow)\nhttp://localhost:5300\nWarehouse + Durable Jobs"]

    Feed -. "PackageReference" .-> CP
    Feed -. "PackageReference" .-> CRM
    Feed -. "PackageReference" .-> INV

    CP -- "HMAC-SHA256 Signed\nInvalidation Webhooks" --> CRM
    CP -- "HMAC-SHA256 Signed\nInvalidation Webhooks" --> INV
    CRM -- "Authoritative Write-Time\nState Check" --> CP
    INV -- "Authoritative Job-Time\nState Check" --> CP
```

| Demo App | Port | What You Can Try in the UI |
|---|---|---|
| **Control Plane Portal** | `:5100` | Provision tenants, trigger backend-driven lifecycle changes, test `data-plane-member` RBAC rejection (`403`), simulate an audit outage (`FailClosed` rollback), verify the SHA-256 audit hash chain, inspect the HMAC outbox, and issue/revoke break-glass bypass grants. |
| **PulseCRM** | `:5200` | Switch between 10 real HS256 JWT personas (single-tenant, multi-tenant, `ReadOnly`, `Suspended`, `Archived`, forged claim, expired JWT, platform admin w/o bypass), manage Accounts & Deals, toggle **Include Soft-Deleted**, flood cache quotas, burst rate limits, and run live attacks in the **Security Lab**. |
| **StockFlow Inventory** | `:5300` | Manage warehouse SKUs, run tenant-scoped bulk restock/delete (`ExecuteUpdateForTenantAsync` / `ExecuteDeleteForTenantAsync`), enqueue durable `TenantWorkItem<T>` jobs, replay duplicate idempotency keys (`SkippedDuplicate`), and trigger **Fan-Out (All Tenants)** with 7-outcome reporting. |

---

## Packages Included (`src/`)

| Package | Responsibility | External Deps |
|---|---|---|
| `MultiTenantSaas.Abstractions` | Contracts (`TenantId`, `TenantSlug`, immutable `ITenantContext`, 8-state `TenantStatus`, `ITenantResolver`, `ITenantAuthorizationService`, `ITenantStorageProvider`, `ITenantAuditSink`, `ITenantWorkItem<T>`) | **Zero** |
| `MultiTenantSaas.Core` | Runtime engine (`Context`, `Resolution`, `Authorization`, `Metadata`, `Lifecycle`, `Auditing`, UUIDv7 generator) | DI / Logging / Options Abstractions |
| `MultiTenantSaas.AspNetCore` | 8-step middleware, JWT/API Key/Header/Subdomain/Route extractors, endpoint markers, RFC 9457 `ProblemDetails`, layered rate limiting | ASP.NET Core |
| `MultiTenantSaas.EntityFrameworkCore` | EF Core 10 Named Query Filters, `SaveChangesInterceptor`, bulk wrappers, schema allowlist, controlled model cardinality, DB pool governor, connection lifecycle, SQL Server `SESSION_CONTEXT` RLS generator & interceptor | EF Core 10 |
| `MultiTenantSaas.Caching` | Namespaced versioned keys (`t:{id}:v{ver}:{key}`), entry-count + serialized-byte quotas, invalidation bus | DI / Logging Abstractions |
| `MultiTenantSaas.BackgroundJobs` | `TenantWorkItem<T>` envelope serialization, idempotency, fresh-scope context rehydration, fan-out scheduler | DI / Logging Abstractions |
| `MultiTenantSaas.Observability` | OpenTelemetry traces (`tenant.id` on traces/logs **only**) & bounded-cardinality metrics (zero `tenant.id` metric tags) | DI / Logging Abstractions |
| `MultiTenantSaas.ControlPlane` | Optional provisioning orchestrator (idempotency, locking, retries, compensation, race safety) & RBAC-protected endpoints | ASP.NET Core |
| `MultiTenantSaas.Analyzers` | Roslyn compile-time guardrails (`MT001`–`MT004`) targeting `netstandard2.0` | Roslyn (build-time only) |

---

## Quick Start (Windows / .NET 10)

### Run the Complete Verification Suite (One Command)
Verifies all 9 package SHA-256 hashes, restores all demos with `--locked-mode`, runs all **97 automated tests**, and executes the **live 3-process cross-application E2E suite (Scenarios A–E)**:
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\verify-all.ps1
```

### Launch All 3 Interactive Demo Web Apps
```powershell
powershell -NoProfile -ExecutionPolicy Bypass -File .\demos\start-demos.ps1
```
Then open:
- Control Plane Portal: http://localhost:5100
- PulseCRM: http://localhost:5200
- StockFlow Inventory: http://localhost:5300

Press `Ctrl+C` to stop all three processes cleanly.

### Build & Test Core Framework Only
```powershell
dotnet build MultiTenantSaas.slnx
dotnet test MultiTenantSaas.slnx
```

---

## Verification Summary (Actual Executed Results)

- **Core Framework Solution (`MultiTenantSaas.slnx`):** 18/18 projects build with **0 warnings, 0 errors** (`TreatWarningsAsErrors=true`, `AnalysisLevel=latest-recommended`)
- **Automated xUnit Tests:** **97 passed, 0 failed, 0 skipped**
  - Framework `UnitTests`: 30/30
  - Framework `AnalyzerTests`: 2/2
  - Framework `ArchitectureTests` (NetArchTest): 7/7
  - Framework `IntegrationTests`: 12/12
  - Framework `IsolationTests` *(incl. live SQL Server 2025 LocalDB RLS & 50-tenant stress test)*: 18/18
  - Demo `ConsumerConformanceTests` *(NuGet-only, incl. external `MT001`–`MT004` negative builds + live SQL Server LocalDB RLS)*: 11/11
  - Demo `Demo.ControlPlane.Tests`: 8/8
  - Demo `Demo.Crm.Tests`: 5/5
  - Demo `Demo.Inventory.Tests`: 4/4
- **Live 3-Process Cross-App E2E (`verify-gate6-e2e.ps1`):** Scenarios **A, B, C, D, and E** all passed (including disabled-webhook write/job blocking, replay rejection, and full restart recovery)
- **Live Browser Walkthrough (`:5100`, `:5200`, `:5300`):** Passed with **0 JS console errors** and **0 CSP violations**

> **Honest Production Note:** Passing these suites proves the **`MultiTenantSaas` NuGet packages** enforce their documented guarantees. The demo hosts use demo-only adapters (ephemeral HS256 dev JWT issuers, SQLite, local file audit anchor, in-memory invalidation/locks). See [PRODUCTION-HARDENING-ROADMAP.md](docs/PRODUCTION-HARDENING-ROADMAP.md) for what to swap in before live production deployment.

---

## Repository Structure

```text
MultiTenantSaas/
├── MultiTenantSaas.slnx
├── Directory.Build.props              # Shared .NET 10, nullable, strict analyzer rules
├── Directory.Packages.props           # Central Package Management + patched CVE pins
├── verify-all.ps1                     # One-command reproducible verification
├── src/                               # 9 reusable NuGet library projects
├── tests/                             # Unit, Integration, Isolation, Architecture, Analyzer tests
├── samples/                           # Minimal reference API hosts
├── benchmarks/                        # BenchmarkDotNet hot-path benchmarks
├── docs/
│   ├── ADOPTION-GUIDE.md              # Step-by-step NuGet integration guide
│   ├── SECURITY-MODEL.md              # Guarantees, threat model, SQL Server RLS checklist
│   ├── PRODUCTION-HARDENING-ROADMAP.md# Production rollout tracker
│   ├── adr/                           # ADR-001 through ADR-006
│   └── operations/                    # Multi-region, migrations, DR, retention, SemVer
└── demos/                             # 3 standalone NuGet-only web apps + conformance suite
    ├── local-feed/                    # Immutable 1.0.2-demo.1 .nupkg files + SHA-256 manifest
    ├── artifacts/reports/             # Preserved TRX, analyzer, E2E & summary reports
    ├── scripts/                       # Manifest generator, integrity check, 3-process E2E
    ├── ConsumerConformanceTests/      # NuGet conformance + MT001-MT004 negative builds
    ├── Demo.ControlPlane.Web/         # Operator Portal (:5100) + tests
    ├── Demo.Crm.Web/                  # PulseCRM (:5200) + tests
    ├── Demo.Inventory.Web/            # StockFlow (:5300) + tests
    ├── start-demos.ps1                # Unified 3-app launcher
    ├── FINAL-VERIFICATION.md          # Complete audit & bug-fix record
    └── README.md                      # Demo setup & troubleshooting
```

---

## Further Reading

- [Developer Adoption Guide (NuGet Only)](docs/ADOPTION-GUIDE.md)
- [Security Model, Guarantees & Limitations](docs/SECURITY-MODEL.md)
- [Production Hardening Roadmap](docs/PRODUCTION-HARDENING-ROADMAP.md)
- [Final Verification Report](demos/FINAL-VERIFICATION.md)
- [Architecture Decision Records (ADR-001 to ADR-006)](docs/adr/)
- [Multi-Region, Migrations, DR & Retention Runbook](docs/operations/multi-region-dr-retention.md)

## License

[MIT License](LICENSE) — Copyright (c) 2026 Bhavik
