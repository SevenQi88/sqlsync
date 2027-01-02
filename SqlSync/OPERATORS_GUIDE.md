# SqlSync — Operator's Guide

> Operator's guide for DBAs and SQL administrators using SqlSync to keep AlwaysOn Availability Group nodes in sync and to perform day-to-day operations.
> Last regenerated from source on 2026-05-19.

---

## 1. What is SqlSync?

SqlSync automatically synchronizes SQL Server **instance-level** objects from a designated **Primary** node to one or more **Secondary** nodes — typically across the replicas of an AlwaysOn Availability Group. Objects synchronized include:

- **Logins** (SQL and Windows, including password hashes)
- **Server Role** memberships, and server permissions given directly to logins and roles
- **Custom messages, Database Mail and SQL Agent proxies**, as one group (without passwords)
- **SQL Agent Operators**
- **SQL Agent Alerts** + notifications
- **SQL Agent Jobs** with steps and schedules
- **Linked Servers**

The system has two halves:

| Component | What it does | Where it runs |
|---|---|---|
| **Web Application** (`SqlSync.Web`) | Management console: register instances, define sync groups, configure schedules, view history | IIS server |
| **Worker Service** (`SqlSync.WorkerService`) | Background sync engine — runs scheduled syncs, AG role checks, daily email summaries | Windows Service |

Both share a central state database called `SqlSyncDb`.

---

## 2. Getting Started

### Prerequisites

| Requirement | Details |
|---|---|
| .NET 10 Hosting Bundle | Install on **both** the IIS server and the worker host |
| SQL Server (central) | Where `SqlSyncDb` lives; needs Database Mail configured for email reports |
| Network | Both processes must be able to reach the central DB and every managed SQL instance |
| Permissions | The SQL login used in connection strings must be `sysadmin` (or equivalent) on every managed instance |

### First-Time Setup

1. **Run the schema scripts** on the central SQL Server, in order:
   - `db/01_CreateCentralDb.sql` — creates the `SqlSyncDb` database and core tables
   - `db/02_CreateAuthTables.sql` — creates `AppUsers` and `UserSyncGroupAccess`
   - `db/03_CreateMismatchAlertConfig.sql` — creates the dedicated AG mismatch email recipient table (seeds one row from existing email config on upgrade)
2. **Create `appsettings.Local.json`** next to `appsettings.json` in both the web app and worker folders, and put the real values there:
   - `ConnectionStrings:CentralDb` (web app and worker)
   - `DefaultAdmin:Password` (web app only): the first password for the `admin` account. The account is not created until this is set.
3. **Deploy** the web app to IIS and the worker as a Windows Service (see [Deployment & Updates](#12-deployment--updates)).
4. **Log in** at `https://<your-server>/` with the seeded admin account:
   - Username: `admin`
   - Password: the `DefaultAdmin:Password` value you set in step 2
5. **Immediately** change the admin password (sidebar footer → **Change Password**), then remove `DefaultAdmin:Password` from `appsettings.Local.json`.
6. Register your SQL Server instances → create sync groups → enable the schedule.

---

## 3. Login & Roles

### Logging in

1. Browse to the SqlSync URL → you're redirected to `/Account/Login`.
2. Enter username + password, optionally tick **Remember me** (cookie persists across browser restarts).
3. Click **Sign In**.

If AD sign-in is set up (see [Active Directory sign-in](#active-directory-sign-in)), step 2 is not needed: SqlSync detects your Windows account and signs you in when your account, or an AD group you belong to, is registered. If it is not, the sign-in page opens with a message, and you can use a username and password. To use a username and password instead, click **Logout** and sign in on the page that opens.

### Roles

| Role | Capabilities |
|---|---|
| **SysAdmin** | Full access — manage instances, create/delete groups, manage users, purge history |
| **User** | Sees only the sync groups assigned to them in **User Management → Sync Group Access**. Can validate, sync, view history for those groups. Cannot manage instances or other users. |

### Changing your password

Click **Change Password** in the sidebar footer → enter current → enter new (min 6 chars) → confirm. AD users do not have this link, because their password is managed in Active Directory.

### Logging out

Click **Logout** in the sidebar footer. Session cookies are also auto-expired after 8 hours of inactivity. For AD users the limit is 8 hours after signing in, and then their AD groups are checked again.

---

## 4. The Dashboard

> **Help:** the sidebar has a **Help** page that explains every screen. The question mark next to a page title opens the help for that page.

The Dashboard is the landing page after login. It shows:

- **Active sync groups** with their primary instance and last sync status
- **Recent sync history** (latest 5–10 runs across all groups)
- **AG role status** per registered instance — a red banner appears if any mismatch is currently outstanding
- A **Re-check AG Roles** button to force an on-demand role check

If you see the **⚠️ AG Role Mismatch(es) Detected!** banner, a failover may have happened and sync is suspended for affected groups. See [AG Role Monitoring](#9-ag-role-monitoring).

---

## 5. Managing SQL Instances

**Sidebar → Instances** (SysAdmin only).

### Add an instance

1. Click **Add New Instance**.
2. Fill in:
   - **Instance Name** — friendly identifier (e.g. `SQL-NODE1`)
   - **Description** — optional notes
   - **Role** — `Primary` or `Secondary`. *This must match the instance's actual AG role.*
   - **Sign In to SQL Server With** — one of two ways:
     - **SQL Server login**: enter the login after `User Id=` in the connection string, and its password in the **Password** box.
     - **Windows account**: no login or password. The website and the Worker connect as the accounts they run under (in IIS, the app pool identity), and both need `sysadmin` or equivalent on that server. A Windows account or group name never works in `User Id=`.
   - **Connection String** — filled in from the instance name. You can change it; the choice above only replaces the sign-in part.
   - **Active** — checked by default
3. Click **Test Connection** to verify connectivity before saving.
4. Click **Save**.

### Edit an instance

Click **Edit** (pencil icon). Modify any field. Leave the **New Password** field blank to keep the existing password; enter a new value to rotate.

### Deactivate

Edit → uncheck **Active** → Save.
A **deactivated** instance cannot be selected as a primary or secondary in any group, but the record is preserved (and its sync history remains intact).

> **Note:** An instance currently used in an active sync group cannot be deactivated. Remove it from the group first.

### Delete

Click **Delete** (trash icon). Hard delete is only permitted when the instance is already inactive — protects against accidentally orphaning sync configuration.

---

## 6. Managing Sync Groups

**Sidebar → Sync Groups**.

### Create a group

1. Click **Add New Group**.
2. Fill in:
   - **Group Name** — e.g. `PRD-AG1`
   - **Description** — optional
   - **Primary Instance** — only `Primary`-role instances appear in this dropdown
   - **Secondary Instances** — multi-select; one or more `Secondary`-role instances
3. Click **Save**. SqlSync inserts a default `SyncConfiguration` row with all toggles ON and 60-minute interval.

### Configure sync settings

After creating, click **Edit** → scroll to **Sync Configuration**:

| Setting | What it controls |
|---|---|
| Sync Logins | Push logins (with password hashes) from primary to all secondaries |
| Sync Server Roles and Permissions | Push server role memberships, and server permissions granted or denied directly to logins and user-defined roles. Permissions that only a secondary has are kept. |
| Custom Messages, Database Mail and Proxies | Pushes all three together. If one object fails, none are copied. Existing mail accounts, profiles and proxies are not changed. Enter passwords by hand where the history says PASSWORD NEEDED. |
| Sync Operators | Push `msdb.dbo.sysoperators` rows |
| Sync Alerts | Push `msdb.dbo.sysalerts` + their notifications |
| Sync Jobs | Push SQL Agent jobs, including steps, schedules and notifications. Jobs are always **disabled** on secondaries. A job is dropped & recreated only when its definition differs. |
| Sync Linked Servers | Push linked-server definitions. Password-based login mappings must be added manually on each secondary. They are kept unless the connection definition changes, which re-creates the linked server. |
| Interval (minutes) | How often the Worker syncs this group. Default 60. |
| Exclude Logins | JSON array of login names to skip, e.g. `["login1","login2"]`. They are also never added to server roles or given permissions. |
| Exclude Jobs | JSON array of job names to skip, e.g. `["job1","job2"]`. Use it for jobs that must stay enabled on both servers. |

### Trigger a manual sync

On the **Sync Groups** list, click the **Sync** (▶) button next to a group. The run executes immediately under the trigger type `Manual` and appears in **Sync History**.

### Validate

The **Validate** button on a group opens a menu with two choices. You can also switch between them with the tabs on the results page. Both are read-only: nothing is modified.

**Objects SqlSync can sync** compares logins, server roles, direct permissions, messages, Database Mail, proxies, jobs, alerts, operators and linked servers on the primary with every secondary and reports the differences. It skips excluded logins and jobs, and flags jobs that are enabled on a secondary.

**Objects SqlSync does not sync** compares certificates, server settings (`sp_configure`), server triggers, credentials that no proxy uses, and permissions of the `public` role. A sync never changes these, so fix any difference by hand. Settings and `public` permissions are listed only when they differ.

---

## 7. Sync History

**Sidebar → Sync History**.

### Viewing history

Shows the 100 most recent sync runs across all groups (filtered by your access if you're a `User`). Columns: Group, Trigger Type, Started, Duration, Status, Summary.

### Status values

| Status | Meaning |
|---|---|
| `Success` | Everything synced cleanly |
| `PartialSuccess` | Some items failed, or a secondary could not be reached — drill in for specifics |
| `Failed` | The run stopped — usually because the primary could not be reached or its live AG role could not be checked |
| `Skipped` | Pre-sync guard rejected — the primary's configured role or its live AG role is not `Primary`. Nothing was copied. Resolve any AG role mismatch and try again. |

### Drilling in

Click **Detail** on any row. The detail page lists every item touched by that run: object type (Login, Job, …), object name, action (`Created`, `Updated`, `Skipped`, `Failed`), target instance, and any error message. Use this to confirm what changed and to debug failures.

### Purging old logs

Click **Purge History** → enter retention days → confirm. Rows in `SyncHistory` and `SyncHistoryDetail` older than the cutoff are permanently deleted.

---

## 8. Email Reports

**Sidebar → Email Reports**.

### Prerequisites

1. **Database Mail** must be configured on the central SQL Server hosting `SqlSyncDb`.
2. A mail profile must exist (default name: `Default`).
3. The SqlSync app's connection user needs permission to execute `msdb.dbo.sp_send_dbmail`.

### Configure a group's email

Click **Configure** next to a sync group:

| Field | Effect |
|---|---|
| Enable Reports | Master on/off for this group |
| Mail Profile | Database Mail profile name (case-sensitive) |
| To Addresses | Semicolon-separated recipients |
| CC Addresses | Optional CC list |
| Subject Prefix | Tag added to all subjects, e.g. `[SqlSync]` |
| After Each Sync | Email immediately after every sync run |
| Failure Only | Only email when sync failed or partial-failed |
| Daily Summary | One summary per day at the time below |
| Daily Summary Time | Server local time, HH:MM:SS. Sent at or shortly after this time. |

Save.

### Test / send / history

- **Test Mail** — sends a one-line test message to the To list, confirming Database Mail is reachable
- **Send Report** — sends an on-demand report for the group right now
- **Email History** — lists every email sent for this group, with status and any SQL error text

---

## 9. AG Role Monitoring

### What it does

Every `AgRoleCheck:IntervalMinutes` minutes (default **5**), the Worker Service compares each registered instance's configured `Role` against its actual AG role. Any mismatch is recorded in `AgRoleMismatchLog` and triggers an alert email.

### Why it matters

If a failover happens and the SqlSync `Role` on an instance is no longer correct, blindly running sync would push data in the wrong direction. Before every run, the **pre-sync guard** reads the primary's live AG role as well as its configured role. If either is not `Primary`, the run is recorded as `Skipped` and nothing is copied, until an operator updates the roles and the group's primary instance.

### Viewing mismatches

**Sidebar → Mismatch Log** (SysAdmin only). Each row shows:
- Instance
- Configured role vs actual AG role
- When it was detected
- When (and if) it was resolved

### Resolving a mismatch

1. **Verify** the actual AG role in SQL Server.
2. Go to **Instances** → **Edit** the affected instance → set **Role** to match reality → Save.
3. After a failover, enable the needed SQL Agent jobs on the new primary **before** you change the group's **Primary Instance**. The next sync disables them on the old primary, so check there first which ones were enabled.
4. **Sync Groups** → **Edit** each affected group → set the new **Primary Instance** → Save.
5. The Worker flips the mismatch row to resolved on its next 5-minute cycle and sends a resolution email. If an instance can't be reached, its mismatch stays open.

### Alert email policy

- **One detection email** per mismatch, with no daily reminders. A worker restart does not send it again (gated by `AlertEmailSentDate`).
- **One resolution email** per resolved mismatch (gated by `ResolutionEmailSentAt`).

### Configuring who gets mismatch alerts

**Sidebar → Mismatch Alerts** (SysAdmin only). This page manages the dedicated recipient list for AG Role Mismatch detection and resolution emails. It is separate from per-group **Email Reports** — those send sync run notifications; this sends only mismatch events.

Each row is an independent delivery target with its own:
- **Enabled** toggle
- **To Addresses** (required, semicolon-separated)
- **Cc Addresses** (optional)
- **Mail Profile** — Database Mail profile name on the central server
- **Subject Prefix** — defaults to `[SqlSync]`
- **Description** — free-form note

Add multiple rows if you want to notify separate teams (e.g. DBA on-call + management distribution list). The worker iterates over every enabled row and sends one email each.

**Test mail** — Click the **Test** button next to a row to send an immediate test message verifying the profile and recipients work end-to-end.

**If no row is enabled**, no mismatch emails are sent and the Worker logs a warning to the Windows Event Log (Application log, source `SqlSync.WorkerService`). You will still see the mismatch in **Mismatch Log**, but no one is paged.

**Upgrade behavior** — If you ran `db/03_CreateMismatchAlertConfig.sql` after upgrading and at least one enabled `EmailReportConfiguration` existed at that time, the migration script seeded one mismatch alert row from it so post-upgrade alerts keep flowing. Edit that row (or add new ones) to refine the recipient list.

---

## 10. User Management

**Sidebar → User Management** (SysAdmin only).

### Create a user

1. **Add User** → fill in Username, Display Name, Password (min 6), Confirm Password.
2. Pick **Role**: `User` or `SysAdmin`.
3. Click **Create User**.

### Active Directory sign-in

A registered AD user signs in with their Windows account. If an AD group is registered, all its members can, and they do not need a user of their own. Groups are usually easier to manage, because access then follows changes in AD.

For a local test with `dotnet run`, no IIS setting is needed: the website asks for the Windows account itself.

**Set up the web server once:**

1. The server must be joined to the domain.
2. If you are updating from an earlier version, run `db/02_CreateAuthTables.sql` again on the central database. It adds the columns for AD sign-in and keeps all existing data. Run it before you update the website, because adding any user needs those columns.
3. Install and turn on Windows Authentication, and keep Anonymous Authentication on. In PowerShell as Administrator, with your own site name:

   ```powershell
   Install-WindowsFeature Web-Windows-Auth
   & "$env:windir\System32\inetsrv\appcmd.exe" set config "SqlSync" -section:system.webServer/security/authentication/windowsAuthentication /enabled:true /commit:apphost
   & "$env:windir\System32\inetsrv\appcmd.exe" set config "SqlSync" -section:system.webServer/security/authentication/anonymousAuthentication /enabled:true /commit:apphost
   ```

4. Make sure browsers treat the SqlSync address as a **Local intranet** site, for example through Group Policy. Otherwise the browser asks for the Windows username and password. If the user cancels, the normal sign-in page is shown.

**Register a user or group:**

1. **Add AD User or Group** → enter the name as `DOMAIN\User` or `DOMAIN\Group`, a Display Name and a **Role**.
2. Click **Add**. SqlSync looks the name up in Active Directory and refuses names it cannot find and built-in groups such as `BUILTIN\Users`.
3. For the `User` role, tick the sync groups that the user or the group's members may use.

**How it works:**

- Members of groups inside the registered group are included.
- Someone who matches several records, for example their own and a group's, gets the highest role and the sync groups of all of them. To block one person completely, also remove them from every registered group.
- A sync group created by an AD user is given to their own record. If they have none, it is given to their AD group, so every member can use it.
- Deactivating a group or changing its role takes effect on the next click. Adding or removing someone in AD takes effect the next time they sign in to SqlSync. Windows itself may need them to sign out and in again first.
- Keep at least one SysAdmin with a password, in case Active Directory is unavailable.
- Avoid registering very large groups such as `Domain Users`, especially as SysAdmin.

### Edit a user

1. Click **Edit** next to a user.
2. Modify Display Name, Role, Active.
3. **Assign Sync Group Access**: tick the groups this user should see and operate on. *(SysAdmin users always see all groups regardless.)*
4. Optionally **Reset Password** (leave blank to keep current). AD users and groups have no password here.
5. Save Changes.

### Deactivate

- Deactivating preserves the account but blocks login. A signed-in user is signed out on their next click, and the same applies when their role changes. You cannot deactivate your own account, or an AD group you signed in with.
- Users are deactivated, not deleted. To let someone in again, edit the record and tick **Active**.

---

## 11. Windows Service

The Windows Service is named **SqlSyncWorker** (display name *"SqlSync Synchronization Service"*).

### Service management

Open Command Prompt or PowerShell as Administrator on the worker host:

```powershell
sc.exe start   SqlSyncWorker     # start
sc.exe stop    SqlSyncWorker     # stop
sc.exe query   SqlSyncWorker     # status
```

Or use **services.msc** in Windows.

### What it does each minute

The worker wakes up every 1 minute and:
1. Runs the AG role check if its interval has elapsed → emits any pending detection/resolution emails.
2. For each active sync group whose `IntervalMinutes` has elapsed since the last run → executes a full sync via `SyncOrchestrator.RunAsync`. Servers that are not in an availability group are left out; they sync only with **Sync Now**.
3. For each group with daily summary enabled, if the configured time has passed and no summary was sent today → emails the daily summary.

A restart causes one extra tick at boot; sync modules are idempotent so this is harmless.

### Logs

Warnings and errors from the Worker go to the **Windows Event Log**: Event Viewer → Windows Logs → Application, source `SqlSync.WorkerService`. Application logs are not written to the central database.

Sync results are stored in `SqlSyncDb` and shown under **Sync History**. To list recent failed runs directly:

```sql
SELECT TOP 100 *
FROM SyncHistory
WHERE Status = 'Failed'
ORDER BY StartedAt DESC;
```

For Windows-level service events (stops, restarts, crash), check the Windows **Event Viewer → Windows Logs → System** filtered to `SqlSyncWorker`.

---

## 12. Deployment & Updates

> **Settings on the server:** published builds contain only placeholder settings. Before updating a server that keeps its real values in `appsettings.json`, copy them to `appsettings.Local.json` in the same folder. Updates overwrite `appsettings.json` but leave `appsettings.Local.json` alone.

### Updating both with the script

Use this when the website and the Worker are on the same server. `deploy\Update-SqlSync.ps1` checks the server, stops both programs, backs up both folders, copies the new files and starts the website. If copying fails, it puts the old files back.

Run it in PowerShell as Administrator, first with `-WhatIf`, which changes nothing:

```powershell
.\Update-SqlSync.ps1 -Source D:\Deploy\publish -WebPath C:\inetpub\SqlSync -WorkerPath C:\Services\SqlSync.Worker -AppPool SqlSync -WhatIf
```

The Worker stays stopped until you run `Start-Service SqlSyncWorker`, or use `-StartWorker`. It syncs as soon as it starts. To go back to an earlier backup, use `-RestoreFrom <backup folder>` instead of `-Source`.

### Updating the web application

```bash
dotnet publish src/SqlSync.Web/SqlSync.Web.csproj -c Release -o publish
```

Then on the IIS server:
1. **Stop** the SqlSync app pool in IIS Manager.
2. Copy contents of `publish\` (excluding the `worker\` subfolder) into the site folder, overwriting.
3. **Start** the app pool.

### Updating the worker service

```bash
dotnet publish src/SqlSync.WorkerService/SqlSync.WorkerService.csproj -c Release -o publish/worker
```

Then on the worker host (PowerShell as Administrator):
```powershell
sc.exe stop  SqlSyncWorker
robocopy "<src>\publish\worker" "C:\Services\SqlSync.Worker" /MIR /XF appsettings.Local.json
sc.exe start SqlSyncWorker
```

### Changing the worker executable path

If you move the worker folder:
```powershell
sc.exe stop   SqlSyncWorker
sc.exe config SqlSyncWorker binPath= "D:\NewPath\SqlSync.Worker\SqlSync.WorkerService.exe"
sc.exe start  SqlSyncWorker
```

> The space after `binPath=` is required by `sc.exe`. Wrap paths with spaces in double quotes.

### First-time IIS configuration

1. Install the **.NET 10 ASP.NET Core Hosting Bundle** on the IIS server. Run `iisreset` after.
2. Create a new App Pool: **No Managed Code**, **Integrated** pipeline, identity = `ApplicationPoolIdentity` (or a domain account if you use Windows auth in any connection strings).
3. Create a Site or Application pointing to the deployed folder, bound to your hostname/port.
4. Grant the app pool identity **Read** on the site folder and **Modify** on `C:\SqlSync\keys` (the DataProtection key ring path — auto-created).

### First-time worker registration

```powershell
sc.exe create SqlSyncWorker `
    binPath= "C:\Services\SqlSync.Worker\SqlSync.WorkerService.exe" `
    start= auto `
    DisplayName= "SqlSync Synchronization Service"
sc.exe start  SqlSyncWorker
```

If running under a domain account, set it via Services.msc → SqlSyncWorker → Log On tab.

---

## 13. Troubleshooting

| Symptom | Where to look / how to fix |
|---|---|
| **"This page can't be reached"** when browsing the site | IIS App Pool not started, or .NET 10 Hosting Bundle missing. Check Event Viewer → Application for ANCM errors. |
| **HTTP 500.30 / 500.31** on startup | App is crashing on startup. Temporarily set `stdoutLogEnabled="true"` in `web.config`, hit the site, then read `logs\stdout*.log` in the site folder. Common cause: invalid connection string in `appsettings.Local.json`. |
| **Login fails with valid password** | Default admin may have been changed. Confirm in `AppUsers` directly. If you've lost SysAdmin access, rename the existing `admin` row in `AppUsers`, set `DefaultAdmin:Password` in the web app's `appsettings.Local.json` and restart the web app. It creates a new `admin` account with that password. |
| **Sync runs come back as `Skipped`** | Pre-sync guard: the primary's configured `Role` or its live AG role is no longer `Primary`. Check **Mismatch Log** and update the instance's role. |
| **Sync fails with "permission denied"** | The connection user on the *target* instance lacks `securityadmin`/`sysadmin`. Grant adequate permission and retry. |
| **Test Connection fails** | Verify server name, login, password, network routing/firewall, and whether `TrustServerCertificate=True` is needed. |
| **Email not sending** | Confirm Database Mail is enabled on the central server, the mail profile name in **Email Reports → Configure** matches a profile in `msdb.dbo.sysmail_profile` exactly (case-sensitive), and the SqlSync connection user can `EXECUTE msdb.dbo.sp_send_dbmail`. |
| **Mismatch alert email never arrives** | Mail profile or recipient address in **Email Reports** wrong, *or* Database Mail queue stalled. Test with **Test Mail** first. |
| **Worker service won't start** | `sc.exe qc SqlSyncWorker` — verify the `binPath` is correct. Event Viewer → System for the crash reason. Most often: connection string wrong or the path was moved without updating the service. |
| **Sync history grew very large** | **Sync History → Purge History** with a retention day count (e.g. 30). For automated retention, schedule a SQL Agent job to `DELETE FROM SyncHistoryDetail WHERE HistoryId IN (SELECT HistoryId FROM SyncHistory WHERE StartedAt < DATEADD(day, -90, GETDATE()))` followed by `DELETE FROM SyncHistory WHERE StartedAt < DATEADD(day, -90, GETDATE())`. |

### Where everything lives

| Thing | Default path |
|---|---|
| Web app | `C:\inetpub\SqlSync.Web\` |
| Worker service | `C:\Services\SqlSync.Worker\` |
| DataProtection keys | `C:\SqlSync\keys\` |
| Central database | `SqlSyncDb` on the server in `ConnectionStrings:CentralDb` |
| Worker stdout (if Windows Service logs failure) | Event Viewer → Application |
| Web stdout (if enabled) | `logs\stdout*` next to `web.config` |

---

## 14. FAQ

**Q: Does SqlSync support more than two replicas?**
Yes — a sync group has one primary and any number of secondaries (rows in `SyncGroupMembers`).

**Q: What happens if the primary is down at sync time?**
The connection fails, the sync run records status `Failed` with the connection error, and the next scheduled tick will try again. Past data is unaffected.

**Q: Are passwords actually pushed every sync?**
No. Every sync compares the password hashes and updates the secondary only when they differ. If someone changes a SQL login's password on the secondary, the next sync sets it back to the primary's.

**Q: Can I temporarily pause a group's schedule without losing settings?**
Edit the group → uncheck **Active** → Save. The Worker skips inactive groups. Re-enable to resume.

**Q: How do I stop the daily summary email?**
**Email Reports → Configure** for that group → uncheck **Daily Summary** → Save. Or uncheck **Enable Reports** to suspend all email for that group.

**Q: Can two SqlSync workers run simultaneously?**
Not currently — both would race on the same `_lastSyncTime` in-memory state and could double-sync. Run a single worker instance.

**Q: How do I rotate the SqlSync DB connection password?**
Update `ConnectionStrings:CentralDb` in **both** `appsettings.Local.json` files (web + worker) and restart both processes.

**Q: Can the same SQL instance be primary in one group and secondary in another?**
Yes. The `Role` column on `SqlInstances` is for the *Active sync direction* — SqlSync uses it to enforce the pre-sync guard. If you have an instance acting as primary for AG1 and secondary for AG2, register it once with role `Primary` (or `Secondary`, whichever matches its actual AG role at any moment) and update it on failover. Use the **Validate** feature to verify direction sanity for each group.

---

*End of manual.*
