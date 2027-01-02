# SqlSync — System Architecture

> Technical reference for developers, DBAs, and operations engineers maintaining or extending the SqlSync platform.
> Last regenerated from source on 2026-05-19.

---

## 1. Overview

**SqlSync** is a .NET 10 solution that synchronizes SQL Server *instance-level* objects (logins, server roles, SQL Agent jobs, operators, alerts, linked servers) from a single **Primary** SQL Server instance to one or more **Secondary** instances participating in the same logical group — typically the nodes of an **AlwaysOn Availability Group (AG)**.

The system has two runtime components plus a shared central database:

| Component | Process model | Role |
|---|---|---|
| **`SqlSync.Web`** | ASP.NET Core MVC application, hosted by IIS via ANCM in-process | Management console: configure instances, groups, schedules; trigger manual syncs; browse history |
| **`SqlSync.WorkerService`** | .NET Worker hosted as a Windows Service | Background sync engine: runs scheduled syncs, AG role checks, daily summary emails |
| **`SqlSyncDb` database** | Plain SQL Server database on a central instance | State store: registered instances, sync groups, sync configuration, history, audit logs, app users |

Both processes share the same `SqlSync.Core` / `SqlSync.Data` / `SqlSync.SyncEngine` libraries and the same central database, so a manual sync triggered from the UI and a scheduled sync triggered by the worker execute identical code paths.

---

## 2. Solution Structure

```
SqlSync/
├── src/
│   ├── SqlSync.Core/             # Domain models, interfaces, DTOs, AuthService
│   ├── SqlSync.Data/             # Dapper-based repositories + DbConnectionFactory + ValidationService
│   ├── SqlSync.SyncEngine/       # SyncOrchestrator + 6 ISyncModule implementations
│   ├── SqlSync.Web/              # ASP.NET Core MVC web application
│   │   ├── Controllers/          # 10 controllers (Account, Groups, Help, History, Home, Instances, MismatchAlerts, Reports, Sync, Users)
│   │   ├── Views/                # Razor views, one folder per controller
│   │   ├── Services/             # WebEmailReportService, WebAgRoleCheckService, SessionValidator
│   │   ├── wwwroot/              # favicon only (Bootstrap and icons load from the jsDelivr CDN)
│   │   ├── appsettings.json
│   │   └── Program.cs
│   └── SqlSync.WorkerService/    # Windows Service host
│       ├── Services/             # EmailReportService, AgRoleCheckService (non-web variants)
│       ├── Worker.cs             # BackgroundService scheduler loop
│       ├── appsettings.json
│       └── Program.cs
├── db/
│   ├── 01_CreateCentralDb.sql               # Central state tables (Instances, Groups, Config, History, Email, AG Mismatch)
│   ├── 02_CreateAuthTables.sql              # AppUsers + UserSyncGroupAccess
│   └── 03_CreateMismatchAlertConfig.sql     # Dedicated recipient list for AG mismatch detection/resolution emails
├── publish/                       # IIS-ready output (root) + worker subfolder
└── ARCHITECTURE.md                # this file
```

### Project dependency graph

```mermaid
graph TD
    Core["SqlSync.Core<br/>(models, interfaces, DTOs, AuthService)"]
    Data["SqlSync.Data<br/>(Dapper repos, ValidationService)"]
    Engine["SqlSync.SyncEngine<br/>(SyncOrchestrator + ISyncModules)"]
    Web["SqlSync.Web<br/>(ASP.NET Core MVC)"]
    Worker["SqlSync.WorkerService<br/>(Windows Service)"]

    Data --> Core
    Engine --> Core
    Web --> Core
    Web --> Data
    Web --> Engine
    Worker --> Core
    Worker --> Data
    Worker --> Engine

    classDef shared fill:#e0f0ff,stroke:#0a5;
    classDef host fill:#fff0e0,stroke:#c70;
    class Core,Data,Engine shared
    class Web,Worker host
```

`Core` is a pure domain library — it has no SQL or web dependencies, so it can be referenced by anything without dragging in heavy assemblies.

---

## 3. Technology Stack

| Layer | Technology |
|---|---|
| Runtime | .NET 10 (LTS) |
| Web framework | ASP.NET Core 10 MVC, Razor views |
| Hosting (web) | IIS via ANCM v2 (in-process); requires the **ASP.NET Core 10 Hosting Bundle** on the server |
| Hosting (worker) | `Microsoft.Extensions.Hosting.WindowsServices` 10.0.16 |
| Data access | [Dapper](https://github.com/DapperLib/Dapper) on `Microsoft.Data.SqlClient` |
| Auth | Cookie authentication (`Microsoft.AspNetCore.Authentication.Cookies`), bcrypt password hashing (`BCrypt.Net-Next`), DataProtection keys persisted to file system |
| Logging | Built-in .NET logging (`Microsoft.Extensions.Logging`): console and Windows Event Log |
| UI | Bootstrap 5 and Bootstrap Icons (jsDelivr CDN), vanilla JS |
| Database | SQL Server (any reasonably modern version — uses standard catalog views and DMVs); central DB is `SqlSyncDb` |
| Mail | SQL Server Database Mail (`msdb.dbo.sp_send_dbmail`) |
| IDE / build | Visual Studio 2022 / VS Code + `dotnet` CLI |

---

## 4. Projects in Detail

### 4.1 SqlSync.Core

Pure domain library — no I/O, no SQL, no web.

**Models** (`Models/`)
- `SqlInstance`, `SyncGroup`, `SyncGroupMember`, `SyncConfiguration`
- `SyncHistory`, `SyncHistoryDetail`, `SyncModuleResult`
- `EmailReportConfiguration`, `EmailReportHistory`
- `AgRoleMismatch`, `MismatchAlertConfig`
- `AppUser`, `UserSyncGroupAccess`

**DTOs** (`DTOs/`) — wire types used by sync modules and views: `LoginInfo`, `OperatorInfo`, `AlertInfo`, `JobInfo`, `LinkedServerInfo`, `AgRoleStatus`.

**Helpers** (`Helpers/`) — `ExcludeList` (reads the exclude JSON arrays) and `ConnectionStringPassword` (reads and sets passwords, with quoting).

**Interfaces** (`Interfaces/`)
- Repository contracts: `IInstanceRepository`, `ISyncGroupRepository`, `ISyncHistoryRepository`, `IEmailReportRepository`, `IAgRoleMismatchRepository`, `IMismatchAlertConfigRepository`, `IUserRepository`
- Service contracts: `IEmailReportService`, `IAgRoleCheckService`, `ISyncModule`

**Services**
- `AuthService` — bcrypt password hashing, credential validation, matching Windows accounts to registered AD users and groups, default `admin` account seeding
- `InstanceService`, `SyncGroupService` — domain logic that doesn't fit in a repository

### 4.2 SqlSync.Data

Data-access layer. One Dapper-backed repository per Core interface, plus:

- **`DbConnectionFactory`** — Singleton holding the central DB connection string; produces fresh `SqlConnection` instances on demand
- **`AgRoleProbe`** — Reads an instance's server name and live AG role, and keeps "could not be read" separate from "standalone"
- **`ServerPermissions`** — Reads and compares direct server permissions; shared by `PermissionSyncModule` and `ValidationService`
- **`UserMessages`**, **`MailObjects`**, **`AgentProxies`** — Read and compare these objects; shared by `SupportObjectSyncModule` and `ValidationService`
- **`ValidationService`** — Cross-instance comparison logic used by the "Validate" UI feature. `notSynced` selects the objects SqlSync never copies instead of the ones it syncs

All SQL is inline (no EF Core, no migrations framework). Schema is managed by the three scripts in `db/`.

### 4.3 SqlSync.SyncEngine

Heart of the system.

**`SyncOrchestrator`** drives one sync run:
1. Look up the group → resolve the primary instance.
2. Insert a `SyncHistory` header row with status `Running`.
3. **Pre-sync guard**: verify that the primary's configured `Role` and its live AG role are both `Primary`. If not, abort with status `Skipped`. If the live role can't be read, abort with status `Failed`.
4. Build the module pipeline from `SyncConfiguration` flags (`SyncLogins`, `SyncServerRoles`, `SyncDatabaseMail`, `SyncOperators`, `SyncAlerts`, `SyncJobs`, `SyncLinkedServers`).
5. For each secondary (ordered by `SyncOrder`), check that it can be reached and is not the same server as the primary. Then for each module → call `module.ExecuteAsync(primary, secondary, config)`.
6. Persist per-item rows to `SyncHistoryDetail`.
7. Update `SyncHistory` to `Success` / `PartialSuccess` / `Failed`.
8. Trigger a post-sync email report.

**Modules** (`Modules/`) — each implements `ISyncModule.ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)` and returns a `SyncModuleResult` (counters + one `SyncItem` per object):

| Module | What it syncs | Notes |
|---|---|---|
| `LoginSyncModule` | SQL & Windows logins, password hashes and policy, default database, enabled/disabled state | Only differences are written. A SQL login with a different SID is reported as failed, never dropped. Excludes via `ExcludeLoginList` JSON array. |
| `ServerRoleSyncModule` | User-defined server roles and all server role memberships | Adds missing roles and memberships; never removes any. Skips members in `ExcludeLoginList`. |
| `PermissionSyncModule` | Server permissions granted or denied directly to logins and user-defined roles (server, login, role and endpoint level) | Runs with `SyncServerRoles`, after roles. Adds or changes permissions to match the primary; never removes extra ones. Skips `public`, built-in accounts and `ExcludeLoginList`. |
| `SupportObjectSyncModule` | Custom messages, Database Mail accounts and profiles, SQL Agent proxies and their credentials | Runs with `SyncDatabaseMail`. One transaction: all or nothing. Adds missing mail objects and proxies and never changes existing ones. No passwords. |
| `OperatorSyncModule` | `msdb.dbo.sysoperators` rows | |
| `AlertSyncModule` | `msdb.dbo.sysalerts` + notifications | |
| `JobSyncModule` | `msdb.dbo.sysjobs` including steps, schedules, notifications and step proxies | Always disabled on the secondary. A job whose definition differs is dropped and recreated in one transaction. |
| `LinkedServerSyncModule` | `sys.servers` linked-server definitions | Options are changed in place. Dropped and recreated only when the connection definition differs, which resets login mappings to self-mapping. |

Adding a new sync target = implement `ISyncModule`, add a `SyncXxx` flag to `SyncConfiguration`, register the module in `SyncOrchestrator.BuildModules`.

### 4.4 SqlSync.Web

ASP.NET Core MVC application. Cookie auth, DI-wired services, built-in .NET logging.

**Controllers** (10):

| Controller | Routes | Purpose |
|---|---|---|
| `HomeController` | `/`, `/Home/Error` | Dashboard — active groups, recent sync history, AG role status, mismatch count |
| `AccountController` | `/Account/Login`, `/Logout`, `/AccessDenied`, `/ChangePassword` | Auth flow |
| `InstancesController` | `/Instances/*` | CRUD on `SqlInstances`, test connection, AG mismatch log |
| `GroupsController` | `/Groups/*` | CRUD on `SyncGroups` + `SyncGroupMembers` + `SyncConfiguration`, validate, manual sync |
| `SyncController` | `/Sync/Run`, `/Sync/Validate` | Manual sync trigger and validation endpoints |
| `HistoryController` | `/History/*` | Browse `SyncHistory`, drill into `SyncHistoryDetail`, purge old rows |
| `ReportsController` | `/Reports/*` | Email report configuration, test mail, send report, email history |
| `MismatchAlertsController` | `/MismatchAlerts/*` | SysAdmin-only recipient list for AG Role Mismatch detection/resolution emails (separate from per-group Email Reports) |
| `UsersController` | `/Users/*` | SysAdmin-only user management + sync-group access matrix |

**Services** (`Services/`)
- `WebEmailReportService` — wraps `IEmailReportService` for the web process (uses its own DI scope)
- `WebAgRoleCheckService` — same pattern for AG role checks initiated from the UI

**Authentication & authorization**
- All controllers carry `[Authorize]` by default; `AccountController` actions are `[AllowAnonymous]` for login.
- Authorization is dual-track:
  - `User.IsInRole("SysAdmin")` → unrestricted
  - Otherwise → `CanAccessGroupAsync(groupId)` checks `UserSyncGroupAccess`. Creating or editing a group also checks that the user may use every selected instance.
- `SessionValidator` checks the cookie against `AppUsers` on every request, so deactivating a user or changing their role takes effect at once.
- `WindowsSignIn` tells whether AD sign-in can be used, `WindowsAccountLookup` finds the SID of a user or group by name, and `UserClaims` returns the ids of the `AppUsers` records behind the current user.

### 4.5 SqlSync.WorkerService

Windows Service host. Single `BackgroundService` named `Worker` runs a 1-minute loop:

```mermaid
flowchart TD
    Start([Worker started]) --> Tick{wait 1 min}
    Tick --> RoleCheck{role-check<br/>interval elapsed?}
    RoleCheck -- yes --> RunRoleCheck[CheckAllInstanceRolesAsync<br/>SendPendingDetectionAlerts<br/>SendPendingResolutionAlerts]
    RoleCheck -- no  --> ForEachGroup
    RunRoleCheck --> ForEachGroup[For each active SyncGroup]
    ForEachGroup --> DueCheck{group's<br/>IntervalMinutes elapsed?}
    DueCheck -- no  --> Summary
    DueCheck -- yes --> RunSync[SyncOrchestrator.RunAsync]
    RunSync --> Summary{daily summary time<br/>passed + not<br/>already sent today?}
    Summary -- yes --> SendSummary[SendDailySummaryAsync]
    Summary -- no  --> NextGroup
    SendSummary --> NextGroup[next group]
    NextGroup --> Tick
```

Key behaviors:
- **Per-group cadence** — Each group has its own `IntervalMinutes`. The loop ticks every minute and only runs syncs that are actually due. Scheduled runs leave out servers that are not in an availability group; those sync only from the website.
- **AG role check** — Configured by `AgRoleCheck:IntervalMinutes` (default 5 min). Compares each registered instance's configured role to its actual AG role and records `AgRoleMismatchLog` rows.
- **Daily summary** — Each group with `SendDailySummary=1` gets one summary per day, at the first tick at or after `DailySummaryTime` (server local time), whether or not a sync is due. `EmailReportHistory` stops a restart from sending it twice.
- **Email idempotency** — Mismatch detection/resolution emails are gated by `AlertEmailSentDate` / `ResolutionEmailSentAt` columns so a worker restart can't duplicate.

---

## 5. Database Schema

The central database `SqlSyncDb` holds all application state. Tables are created idempotently by `db/01_CreateCentralDb.sql`, `db/02_CreateAuthTables.sql` and `db/03_CreateMismatchAlertConfig.sql`.

### Entity diagram

```mermaid
erDiagram
    SqlInstances ||--o{ SyncGroups : "PrimaryInstanceId"
    SyncGroups ||--o{ SyncGroupMembers : "GroupId"
    SqlInstances ||--o{ SyncGroupMembers : "SecondaryInstanceId"
    SyncGroups ||--|| SyncConfiguration : "GroupId"
    SyncGroups ||--o{ SyncHistory : "GroupId"
    SyncHistory ||--o{ SyncHistoryDetail : "HistoryId"
    SqlInstances ||--o{ SyncHistoryDetail : "TargetInstanceId"
    SyncGroups ||--|| EmailReportConfiguration : "GroupId"
    SyncGroups ||--o{ EmailReportHistory : "GroupId"
    SyncHistory ||--o{ EmailReportHistory : "HistoryId"
    SqlInstances ||--o{ AgRoleMismatchLog : "InstanceId"
    AppUsers ||--o{ UserSyncGroupAccess : "UserId"
    SyncGroups ||--o{ UserSyncGroupAccess : "GroupId"

    SqlInstances {
        int InstanceId PK
        nvarchar InstanceName
        nvarchar ConnectionString
        nvarchar Role
        bit IsActive
        int CreatedByUserId FK
    }
    SyncGroups {
        int GroupId PK
        nvarchar GroupName
        int PrimaryInstanceId FK
        bit IsActive
        int CreatedByUserId FK
    }
    SyncGroupMembers {
        int MemberId PK
        int GroupId FK
        int SecondaryInstanceId FK
        int SyncOrder
    }
    SyncConfiguration {
        int ConfigId PK
        int GroupId FK
        bit SyncLogins
        bit SyncServerRoles
        bit SyncOperators
        bit SyncAlerts
        bit SyncJobs
        bit SyncLinkedServers
        int IntervalMinutes
        nvarchar ExcludeLoginList
        nvarchar ExcludeJobList
    }
    SyncHistory {
        int HistoryId PK
        int GroupId FK
        nvarchar TriggerType
        datetime2 StartedAt
        datetime2 CompletedAt
        nvarchar Status
        nvarchar Summary
        nvarchar ErrorMessage
    }
    SyncHistoryDetail {
        int DetailId PK
        int HistoryId FK
        int TargetInstanceId FK
        nvarchar ObjectType
        nvarchar ObjectName
        nvarchar Action
        nvarchar Message
    }
    EmailReportConfiguration {
        int ReportConfigId PK
        int GroupId FK
        bit IsEnabled
        bit SendOnFailureOnly
        bit SendAfterEachSync
        bit SendDailySummary
        time DailySummaryTime
        nvarchar ToAddresses
        nvarchar MailProfileName
    }
    EmailReportHistory {
        int EmailReportId PK
        int GroupId FK
        int HistoryId FK
        nvarchar ReportType
        datetime2 SentAt
        nvarchar Status
    }
    AgRoleMismatchLog {
        int MismatchId PK
        int InstanceId FK
        nvarchar ConfiguredRole
        nvarchar ActualAgRole
        datetime2 DetectedAt
        datetime2 ResolvedAt
        bit IsResolved
        date AlertEmailSentDate
        datetime2 ResolutionEmailSentAt
    }
    MismatchAlertConfig {
        int ConfigId PK
        bit IsEnabled
        nvarchar ToAddresses
        nvarchar CcAddresses
        nvarchar MailProfileName
        nvarchar EmailSubjectPrefix
        nvarchar Description
    }
    AppUsers {
        int UserId PK
        nvarchar Username
        nvarchar PasswordHash
        nvarchar Role
        bit IsActive
        nvarchar WindowsSid "set for an AD user or group"
        bit IsWindowsGroup
    }
    UserSyncGroupAccess {
        int AccessId PK
        int UserId FK
        int GroupId FK
    }
```

### Table summary

| Table | Purpose | Cardinality with sibling |
|---|---|---|
| `SqlInstances` | Registered SQL Server instances | Master list |
| `SyncGroups` | One Primary → many Secondaries | Each row references one `SqlInstances` as PrimaryInstanceId |
| `SyncGroupMembers` | Secondaries belonging to a group | Many-to-one against `SyncGroups`; ordered by `SyncOrder` |
| `SyncConfiguration` | Per-group sync settings | 1:1 with `SyncGroups` (in practice) |
| `SyncHistory` | One row per sync run (manual or scheduled) | N:1 against `SyncGroups` |
| `SyncHistoryDetail` | Item-level results within a run | N:1 against `SyncHistory` |
| `EmailReportConfiguration` | Email rules per group | 1:1 with `SyncGroups` |
| `EmailReportHistory` | Audit log of sent emails | N:1 against `SyncGroups`; optional link to `SyncHistory` |
| `AgRoleMismatchLog` | Detected role-vs-AG-role mismatches | N:1 against `SqlInstances`; emails idempotent via `AlertEmailSentDate` / `ResolutionEmailSentAt` |
| `MismatchAlertConfig` | Dedicated recipient list for AG mismatch alerts | Standalone; one row per recipient target (To+Cc+Profile) |
| `AppUsers` | Application accounts (cookie auth) | Master list |
| `UserSyncGroupAccess` | Many-to-many user × group | Drives non-SysAdmin authorization |

### Index policy

Each table has a clustered index on its primary key. `db/01_CreateCentralDb.sql` also creates these indexes, and adds them to existing databases when it is run again:

| Index | Columns | Used for |
|---|---|---|
| `IX_SyncHistory_StartedAt` | `StartedAt DESC` | Recent history across all groups, and purging old history |
| `IX_SyncHistory_GroupId_StartedAt` | `GroupId, StartedAt DESC` | Recent history for one group |
| `IX_SyncHistoryDetail_HistoryId` | `HistoryId` | Details of one sync run, and purging old details |

`SyncHistory` and `SyncHistoryDetail` still grow over time. Operators can purge old rows from the UI (`History → Purge History`).

---

## 6. Authentication & Authorization

### Auth scheme

- **Cookie authentication**. `Program.cs` configures `AddAuthentication(CookieAuthenticationDefaults.AuthenticationScheme)` with 8-hour sliding expiration and login path `/Account/Login`.
- **DataProtection keys** are persisted to `C:\SqlSync\keys` (overridable via `DataProtection:KeyPath` setting) and tagged with application name `SqlSync`, so cookies survive app pool recycles and continue to validate after the host restarts.
- **Passwords** are stored as bcrypt hashes (work factor 12) in `AppUsers.PasswordHash`.
- **Active Directory** sign-in uses Windows Authentication in IIS. Without IIS (`dotnet run`), the website asks for the Windows account itself (`Microsoft.AspNetCore.Authentication.Negotiate`), over HTTP/1.1 only. An AD user or group is an `AppUsers` row with `WindowsSid` set and no password hash; `IsWindowsGroup` tells which. The login page redirects to `/Account/WindowsLogin` when Windows Authentication is on. If no active row matches, it redirects back to the login page with a notice.
  - That action compares the SIDs of the Windows account and its groups with the registered ones, then issues the same cookie, with one `WindowsRecordId` claim for each matching row. Access is the combination of all of them.
  - The cookie lasts 8 hours without sliding, so AD group changes are picked up.
  - `IISServerOptions.AutomaticAuthentication` is off, so a Windows account alone never counts as signed in.

### Login flow

```mermaid
sequenceDiagram
    actor User
    participant Browser
    participant Web as AccountController
    participant Auth as AuthService
    participant DB as SqlSyncDb

    User->>Browser: navigates to /
    Browser->>Web: GET /  (no auth cookie)
    Web-->>Browser: 302 → /Account/Login
    opt Windows Authentication is on
        Web-->>Browser: 302 → /Account/WindowsLogin
        Browser->>Web: Windows account
        Web->>Auth: SignInWithWindowsAsync(SIDs)
        alt account or one of its groups is registered
            Web->>Browser: Set-Cookie  +  302 → / (signed in)
        else not registered
            Web-->>Browser: 302 → /Account/Login with a notice
        end
    end
    User->>Browser: enters credentials
    Browser->>Web: POST /Account/Login
    Web->>Auth: ValidateCredentialsAsync(user, pass)
    Auth->>DB: SELECT AppUsers WHERE Username=…
    DB-->>Auth: PasswordHash, Role, IsActive
    Auth-->>Web: AppUser (or null)
    alt valid
        Web->>Browser: Set-Cookie: .SqlSync.Auth=…  +  302 → /
    else invalid
        Web-->>Browser: 200 Login with error
    end
```

### Default admin

On every web app startup, `Program.cs` calls `AuthService.SeedDefaultAdminAsync`, which creates a `SysAdmin` user `admin` with the password in `DefaultAdmin:Password` if no `admin` row exists. If that setting is empty, no account is created and a warning is logged. **This password must be changed after first login.**

### Roles

| Role | Capabilities |
|---|---|
| **`SysAdmin`** | Everything: register instances, create/delete groups, manage users, purge history |
| **`User`** | Only sees and operates on sync groups in `UserSyncGroupAccess` for their `UserId`, or for the AD records they signed in with. Can validate, sync, view history for those groups. Cannot manage other users or registered instances. |

`InstancesController`, `UsersController` and `MismatchAlertsController` are SysAdmin-only. The other controllers use this two-track pattern:

```csharp
if (!User.IsInRole("SysAdmin") && !await CanAccessGroupAsync(groupId))
    return Json(new { success = false, message = "Access denied." });
```

---

## 7. Sync Engine — End-to-End Flow

### Trigger paths

```mermaid
flowchart LR
    UI([UI: GroupsController.Sync]) -->|HTTP POST| Web
    Timer([Worker tick: per-group interval]) -->|in-proc| WorkerSvc
    Web[Web process]:::host -->|new scope| Orchestrator
    WorkerSvc[Worker process]:::host -->|new scope| Orchestrator
    Orchestrator[SyncOrchestrator.RunAsync]:::engine
    Orchestrator --> Pipeline[ISyncModule pipeline]:::engine
    Pipeline --> SQL[(Primary &amp; Secondary<br/>SQL instances)]
    Orchestrator --> HistoryRepo[(SyncHistory<br/>SyncHistoryDetail)]
    Orchestrator --> Email[IEmailReportService]

    classDef host fill:#fff0e0,stroke:#c70;
    classDef engine fill:#e0f0ff,stroke:#0a5;
```

Both processes resolve a brand-new DI scope per run, so transient repositories don't bleed state across runs.

### One sync run, in detail

```mermaid
sequenceDiagram
    participant T as Trigger (UI or Worker)
    participant O as SyncOrchestrator
    participant GR as ISyncGroupRepository
    participant IR as IInstanceRepository
    participant HR as ISyncHistoryRepository
    participant Mods as ISyncModule(s)
    participant Pri as Primary SQL
    participant Sec as Secondary SQL
    participant Mail as IEmailReportService

    T->>O: RunAsync(groupId, "Scheduled" or "Manual")
    O->>GR: GetByIdAsync(groupId)
    GR-->>O: SyncGroup + Configuration
    O->>IR: GetByIdAsync(PrimaryInstanceId)
    IR-->>O: SqlInstance
    O->>HR: InsertHistoryAsync(Running)
    HR-->>O: historyId
    O->>Pri: read live AG role
    alt Configured or live role is not Primary
        O->>HR: UpdateHistoryAsync(Skipped)
        O-->>T: SyncResult{Skipped, "possible failover"}
    else
        O->>O: BuildModules(config flags)
        loop For each secondary in group
            O->>IR: GetByIdAsync(secondary)
            loop For each enabled module
                O->>Mods: ExecuteAsync(primary, secondary, config)
                Mods->>Pri: SELECT source objects
                Mods->>Sec: SELECT target objects
                Mods->>Sec: CREATE/ALTER/DROP as needed
                Mods-->>O: SyncModuleResult (counts + messages)
                O->>HR: InsertDetailAsync(per item)
            end
        end
        O->>HR: UpdateHistoryAsync(Success / PartialSuccess / Failed)
        O->>Mail: SendPostSyncReportAsync(groupId, historyId)
    end
```

### Result states

`SyncResult.StatusText` (and `SyncHistory.Status`):

| Status | When |
|---|---|
| `Success` | Orchestrator finished, every module reported `Success=true` and zero per-item failures |
| `PartialSuccess` | Orchestrator finished, but at least one item or module reported a failure |
| `Failed` | Orchestrator threw an unrecoverable exception, or the primary's live role could not be read |
| `Skipped` | Pre-sync guard rejected the run (configured or live role is not `Primary`) |
| `Running` | Run still in flight (header inserted, not yet updated) |

### Failure isolation

Per-module exceptions are caught inside each module and surface as `Failed` rows in `SyncHistoryDetail`. An error that stops a whole module, or a secondary that can't be reached, is also written to `SyncHistory.ErrorMessage`. The orchestrator continues on to the next module / secondary. Only an unhandled exception in the orchestrator itself yields `Failed`. This means a faulty linked-server row never blocks login sync, for example.

---

## 8. AG Role Monitoring

The worker periodically asks each registered active instance "what AG role are you actually playing right now?" via `IAgRoleCheckService.CheckAllInstanceRolesAsync()`. If an instance can't be reached, its mismatch state is left as it is. If the role differs from `SqlInstances.Role`:

1. A row is inserted into `AgRoleMismatchLog` with `IsResolved=0`, `DetectedAt=now`.
2. `SendPendingDetectionAlertsAsync` emails the configured recipients **once per mismatch row**, with no daily reminders (gated by `AlertEmailSentDate`).
3. The next sync run for any group whose primary is in this state is **skipped** by `SyncOrchestrator`'s pre-sync guard.

When the operator updates the instance role to match reality:

1. The mismatch row is flipped to `IsResolved=1`, `ResolvedAt=now`.
2. `SendPendingResolutionAlertsAsync` sends a resolution email once (gated by `ResolutionEmailSentAt`).

This design keeps email noise bounded — at most one detection email and one resolution email per mismatch event, surviving worker restarts.

### Recipient configuration: `MismatchAlertConfig`

Mismatch alerts have a **dedicated recipient table** (`MismatchAlertConfig`), separate from `EmailReportConfiguration`. This avoids the older behavior of broadcasting mismatch alerts to every group's email recipients indiscriminately.

`AgRoleCheckService.SendToAlertConfigRecipientsAsync` reads `IMismatchAlertConfigRepository.GetEnabledAsync()` and sends one email per enabled row, each with its own profile / To / Cc / subject prefix. If no enabled rows exist, alerts are marked sent (with a warning logged) to prevent an infinite retry loop — the mismatch is still visible in the UI's Mismatch Log.

The web UI exposes a SysAdmin-only `MismatchAlertsController` (`/MismatchAlerts`) with CRUD + a per-row **Test Mail** action. On schema upgrade, `db/03_CreateMismatchAlertConfig.sql` seeds one row from the first enabled `EmailReportConfiguration` so post-upgrade alerts continue without manual intervention.

### Why "pre-sync guard"?

If a failover happens between two scheduled syncs and the old primary becomes a secondary, blindly pushing logins/jobs from "primary" → "secondaries" would push data the *wrong way* and could corrupt the truth source. The guard forces a human to acknowledge the role change in the UI before sync resumes, which is intentional friction.

---

## 9. Background Worker Schedule

`Worker.ExecuteAsync` runs forever with a 1-minute heartbeat. Inside each tick:

| Activity | Cadence | Source of cadence |
|---|---|---|
| AG role check + alert emails | Every `AgRoleCheck:IntervalMinutes` (default 5) | `appsettings.json` |
| Per-group scheduled sync | Each group's `IntervalMinutes` (default 60) | `SyncConfiguration.IntervalMinutes` |
| Daily summary email | Once per day, at or shortly after `DailySummaryTime` (server local) | `EmailReportConfiguration` |

In-memory dictionaries (`_lastSyncTime`, `_lastDailySummaryDate`, `_lastRoleCheckTime`) track timing; the worker treats a restart as "I just ticked at startup" — so a freshly-restarted worker may run an extra cycle, which is harmless (sync modules are idempotent by design).

---

## 10. Email Reports

Two implementations of `IEmailReportService`:

- `WebEmailReportService` (web project) — used when the UI clicks **Send Report** or **Test Mail**.
- `EmailReportService` (worker project) — used by the worker for post-sync and daily-summary mails.

Both build an HTML body from a `SyncHistory` (+ details) and call `msdb.dbo.sp_send_dbmail` on the central instance using `EmailReportConfiguration.MailProfileName`. Every sent email is logged in `EmailReportHistory` with status and any SQL error message.

**Prerequisite:** Database Mail must be configured on the central SQL Server, and the mail profile name in `EmailReportConfiguration` must match.

---

## 11. Configuration

Both web and worker projects ship with an `appsettings.json` containing the same set of keys (they're not bound by a shared schema — they happen to read identical sections). The committed files contain placeholders only. Put real values in an `appsettings.Local.json` next to each one: both programs load it after `appsettings.json`, Git ignores it, and `dotnet publish` leaves it out.

| Key | Default | Used by | Effect |
|---|---|---|---|
| `ConnectionStrings:CentralDb` | (none — required) | Both | Central database. Must include `TrustServerCertificate=True` for self-signed SSL. |
| `DefaultAdmin:Password` | (empty) | Web | First password for the `admin` account. Only used when no `admin` row exists. |
| `DataProtection:KeyPath` | `C:\SqlSync\keys` | Web | Where to persist DataProtection keyring so cookies survive recycles. |
| `EmailReport:WebAppBaseUrl` | `http://localhost:5000` | Both (in email templates) | Base URL embedded in email links back to the UI. |
| `EmailReport:DefaultMailProfile` | `Default` | Both | Fallback profile name if a group has none set. |
| `EmailReport:DefaultSubjectPrefix` | `[SqlSync]` | Both | Fallback subject prefix. |
| `AgRoleCheck:IntervalMinutes` | `5` | Worker | How often the worker runs `CheckAllInstanceRolesAsync`. |
| `ForceHttps` | `false` | Web | When `true`, enables `UseHttpsRedirection`. Leave `false` if IIS handles TLS termination. |
| `Logging:LogLevel:*` | (.NET defaults) | Both | Standard .NET log-level config. |

### Environment variables

The standard ASP.NET Core variables apply:

- `ASPNETCORE_ENVIRONMENT` — `Production` is the default for IIS-deployed apps; switches between `appsettings.json` and `appsettings.<Env>.json`.
- `ConnectionStrings__CentralDb` — overrides the JSON value if set, including the one in `appsettings.Local.json`.

---

## 12. Deployment Topology

```mermaid
graph TB
    subgraph LAN["Internal LAN"]
        IIS[Windows Server + IIS<br/>SqlSync.Web<br/>ASP.NET Core 10 Hosting Bundle]:::tier
        WkrHost[Windows Server<br/>SqlSync.WorkerService<br/>as Windows Service]:::tier
        Central[(Central SQL Server<br/>SqlSyncDb database<br/>Database Mail)]:::db

        IIS -->|Dapper / SqlClient| Central
        WkrHost -->|Dapper / SqlClient| Central
    end

    subgraph Targets["Managed AGs"]
        AG1[AG Group 1<br/>Primary + Secondaries]:::ag
        AG2[AG Group 2<br/>Primary + Secondaries]:::ag
    end

    IIS -.connection strings.-> AG1
    IIS -.connection strings.-> AG2
    WkrHost -.connection strings.-> AG1
    WkrHost -.connection strings.-> AG2

    User([Operator browser]):::user
    User -->|HTTPS<br/>cookie auth| IIS

    classDef tier fill:#fff0e0,stroke:#c70;
    classDef db fill:#e0f0ff,stroke:#0a5;
    classDef ag fill:#f0fff0,stroke:#070;
    classDef user fill:#ffffff,stroke:#999;
```

### Deployment artifacts

`dotnet publish` outputs:

- `SqlSync\publish\` — Web app (38 files): everything at the root + `wwwroot\`.
- `SqlSync\publish\worker\` — Worker (67 files): everything inside.

Web → IIS site folder (e.g. `C:\inetpub\SqlSync.Web\`). App pool: **No Managed Code**, Integrated pipeline. The pool identity needs read on the site folder and write to `DataProtection:KeyPath`.

Worker → Windows Service host folder (e.g. `C:\Services\SqlSync.Worker\`). Register with:

```powershell
sc.exe create SqlSyncWorker binPath= "C:\Services\SqlSync.Worker\SqlSync.WorkerService.exe" start= auto
sc.exe start  SqlSyncWorker
```

### Required SQL permissions for SqlSync's own connection

The login used in `ConnectionStrings:CentralDb` must own / be `db_owner` on `SqlSyncDb`. The same login is also used to connect *to each managed instance* via the stored `ConnectionString` on `SqlInstances` — those connections need:

- For sync: `securityadmin` (logins), `serveradmin` (some operations), `sysadmin` is simplest and most common.

In practice the managed servers are managed by DBAs who give SqlSync a sysadmin login.

---

## 13. Logging

Both processes use the built-in .NET logging providers. Application logs are **not** written to the central database, and there is no `Logs` table.

- **Windows Event Log** (Event Viewer → Windows Logs → Application): warnings and errors from both processes.
- **Console**: visible when running locally. Under IIS, set `stdoutLogEnabled="true"` in `web.config` to capture it to a file.

Sync results are stored in the central database. Useful queries:

```sql
-- Recent failed runs
SELECT TOP 100 *
FROM SyncHistory
WHERE Status = 'Failed'
ORDER BY StartedAt DESC;

-- Item-level results for one group
SELECT h.StartedAt, h.Status, d.*
FROM SyncHistory h
JOIN SyncHistoryDetail d ON d.HistoryId = h.HistoryId
WHERE h.GroupId = 42
ORDER BY h.StartedAt DESC;
```

For local web debugging, `appsettings.Development.json` typically lowers log levels.

---

## 14. Extension Points

| Want to… | Where to extend |
|---|---|
| **Sync a new kind of instance-level object** | Implement `ISyncModule` in `SqlSync.SyncEngine.Modules`. Add a `SyncXxx` BIT column to `SyncConfiguration` (and the schema script). Add the module to `SyncOrchestrator.BuildModules`. Wire the checkbox into `Groups/Edit.cshtml`. |
| **Change auth to a different provider (AAD, LDAP, etc.)** | Replace `AddCookie` + `AuthService` in `Program.cs` with the desired provider. Keep `UserSyncGroupAccess` as the authorization mapping; just change how identity is established. |
| **Add a new sync trigger (e.g. webhook)** | Add a new controller action that calls `SyncOrchestrator.RunAsync(groupId, "Webhook")`. The `TriggerType` is just a string label persisted to `SyncHistory`. |
| **Custom Email body / branding** | Edit the templates inside `WebEmailReportService` / `EmailReportService`. The HTML is built in-code (no Razor template engine). |
| **More retention / archiving on history** | `HistoryController.Purge` already exists. For automated retention, add a daily task to `Worker.cs` that calls a `SyncHistoryRepository.PurgeOlderThanAsync(days)` method. |
| **Cross-instance Always Encrypted columns / TDE certs** | Out of scope of current modules. Would warrant a new sync module that copies column master / column encryption keys via `sys.column_master_keys` etc. |

---

## 15. Build, Test, Deploy

### Local build

```bash
dotnet build SqlSync/SqlSync.sln -c Release
```

### Publish (for deployment)

```bash
dotnet publish src/SqlSync.Web/SqlSync.Web.csproj           -c Release -o publish
dotnet publish src/SqlSync.WorkerService/SqlSync.WorkerService.csproj -c Release -o publish/worker
```

This produces a framework-dependent build for 64-bit Windows (the target server installs the ASP.NET Core Hosting Bundle separately). The project files set `win-x64` and English-only library messages for published builds. For self-contained or single-file output add `-r win-x64 --self-contained true /p:PublishSingleFile=true` — note that single-file requires the `*.pdb` to be next to the exe for symbol resolution.

### Deploy via IIS

1. Stop the application pool (or `iisreset /stop` if you don't mind brief downtime).
2. Robocopy contents of `publish\` (excluding `worker\`) to the site path.
3. Start the application pool.

### Deploy worker

```powershell
sc.exe stop  SqlSyncWorker
robocopy "<src>\publish\worker" "C:\Services\SqlSync.Worker" /MIR /XF appsettings.Local.json
sc.exe start SqlSyncWorker
```

### Smoke tests after deploy

- Web responds at the configured binding; `/Account/Login` renders.
- Log in as `admin`, change password.
- Dashboard shows registered instances and recent syncs.
- Trigger a manual sync on a known-good group; verify a new `SyncHistory` row.
- `sc.exe query SqlSyncWorker` → `RUNNING`.
- Check Event Viewer → Windows Logs → Application for new SqlSync, .NET or ASP.NET Core errors, and confirm that recent `SyncHistory` rows are not `Failed`.

---

## 16. Glossary

| Term | Meaning |
|---|---|
| **AG** | Always On Availability Group — SQL Server feature for HA/DR |
| **ANCM** | ASP.NET Core Module (v2) — the IIS native module that hosts .NET apps |
| **Bcrypt** | Password hashing algorithm used for `AppUsers.PasswordHash` |
| **Central DB / `SqlSyncDb`** | The SqlSync application database holding all state |
| **DMV** | Dynamic Management View (`sys.dm_*`) |
| **DTOs** | Data Transfer Objects — wire-format types in `SqlSync.Core.DTOs` |
| **In-process hosting** | ANCM hosting model where the .NET process is loaded into the IIS worker — fastest, the default in `web.config` |
| **Module** | An `ISyncModule` implementation. One per object kind (logins, jobs, …) |
| **Pre-sync guard** | The orchestrator check that aborts a run if the primary's configured `Role` is not `Primary` |
| **Primary / Secondary** | SqlSync's logical labels for an AG node. Must be kept in sync with the actual AG role — see AG Role Monitoring |
| **Sync group** | One primary + N secondaries treated as a unit, with its own `SyncConfiguration` |
| **Worker tick** | The 1-minute heartbeat of `Worker.ExecuteAsync` |
