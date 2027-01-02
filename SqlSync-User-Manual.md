# SqlSync User Manual

- **Version:** 1.2
- **Platform:** ASP.NET Core 10 / SQL Server Always On Availability Groups
- **Audience:** Database Administrators, System Administrators

## Table of Contents

1. [Introduction](#1-introduction)
2. [System Requirements](#2-system-requirements)
3. [Installation & Initial Setup](#3-installation--initial-setup)
   - [3.6 Deployment to Windows Server 2022](#36-deployment-to-windows-server-2022)

4. [Getting Started — First Sync (Quick Start)](#4-getting-started--first-sync-quick-start)
5. [Web Portal User Guide](#5-web-portal-user-guide)
6. [Sync Configuration Reference](#6-sync-configuration-reference)
7. [Always On Failover Handling](#7-always-on-failover-handling)
8. [Email Report Reference](#8-email-report-reference)
9. [Authentication & User Management](#9-authentication--user-management)
10. [Security Guide](#10-security-guide)
11. [Sync Technical Reference](#11-sync-technical-reference)
12. [Windows Service Reference](#12-windows-service-reference)
13. [Troubleshooting](#13-troubleshooting)
14. [appsettings.json Reference](#14-appsettingsjson-reference)
15. [Glossary](#15-glossary)
16. [Servers Without Always On and Migration](#16-servers-without-always-on-and-migration)

## Architecture Overview

Figure 1 illustrates the SqlSync architecture, consisting of the Web Portal, Worker Service, and central `SqlSyncDb` database. Figures 2 to 5 show the basic features.

**Figure 1: SqlSync high-level architecture**

```mermaid
flowchart TD
    Web["SqlSync Web Portal<br/>(configuration and monitoring)"] --> DB[("Central SqlSyncDb database")]
    Worker["SqlSync Worker Service<br/>(execution engine)"] --> DB
```

**Figure 2: SqlSync synchronization pipeline**

```mermaid
flowchart TD
    P["Primary replica"] --> L["1. Logins"] --> R["2. Server roles"] --> M["3. Messages, mail and proxies"] --> O["4. Operators"] --> A["5. Alerts"] --> J["6. SQL Agent jobs"] --> K["7. Linked servers"] --> S["Secondary replicas"]
```

**Figure 3: SqlSync validation (diff) workflow**

```mermaid
flowchart TD
    A["Administrator"] --> V["Run validation<br/>(compare primary and secondary)"] --> D["Display differences<br/>(read-only)"]
```

**Figure 4: SqlSync failover detection and handling**

```mermaid
flowchart TD
    F["AG failover occurs"] --> W["Worker checks AG role"] --> Q{"Role mismatch detected?"}
    Q -- Yes --> S["Suspend sync"]
    Q -- No --> C["Continue sync"]
```

**Figure 5: SqlSync email reporting lifecycle**

```mermaid
flowchart TD
    E["Sync execution"] --> H["Sync history recorded"] --> R["Report generation"] --> M["Database Mail"] --> T["Recipients"]
```

## 1. Introduction

### What is SqlSync?

SqlSync is an ASP.NET Core 10 web application and Windows Service combination that automates the synchronization of SQL Server instance-level objects across Always On Availability Group (AG) nodes. It provides a central management portal where administrators can register SQL Server instances, define sync groups, validate differences between nodes, trigger or schedule syncs, and receive email reports on sync activity.

### Why is it Needed?

SQL Server Always On Availability Groups replicate user databases automatically, but they do **not** replicate instance-level objects. This means that after a failover, the new primary node may be missing:

- SQL Server Logins (and their SIDs)
- Server Role memberships and server permissions
- SQL Agent Operators
- SQL Agent Alerts
- SQL Agent Jobs
- Linked Server definitions

Without these objects in place, applications may fail to connect (orphaned users due to missing logins or SID mismatches), jobs may not run on the new primary, and alerting may be silent. Manually maintaining these objects across multiple nodes is error-prone and time-consuming.

SqlSync solves this by treating the primary replica as the source of truth and continuously pushing instance-level objects to all configured secondary replicas.

### What SqlSync Does

- Discovers and tracks registered SQL Server instances and their current AG roles
- Synchronizes Logins (with SID preservation and hashed password transfer)
- Synchronizes Server Role memberships and server permissions given directly to logins and roles
- Synchronizes custom messages, Database Mail and SQL Agent proxies as one group
- Synchronizes SQL Agent Operators and Alerts
- Synchronizes SQL Agent Jobs (created disabled on secondaries)
- Synchronizes Linked Server definitions (without password-based login mappings)
- Detects AG role mismatches and alerts administrators
- Suspends sync automatically if the source instance is no longer the primary
- Sends HTML email reports after each sync, on a daily schedule, or on demand

### What SqlSync Does NOT Do

- SqlSync does **not** replicate database-level objects (tables, stored procedures, users, etc.) — use AG database replication for that
- SqlSync does **not** manage AG group configuration itself
- SqlSync does **not** perform automatic failover or DNS/listener changes
- SqlSync does **not** copy the passwords of Database Mail accounts and SQL Agent proxies — SQL Server does not expose them
- SqlSync does **not** sync linked server password-based login mappings — SQL Server does not expose these credentials. New linked servers get a self-mapping login only
- SqlSync does **not** store or transmit login passwords in plaintext — only hashed credentials are used

## 2. System Requirements

### SQL Server

| Requirement | Minimum |
|---|---|
| SQL Server version | SQL Server 2016 (13.x) or later |
| Always On AGs | Configured and healthy on all participating nodes |
| SQL Server Agent | Running on all nodes (required for Job/Alert/Operator sync) |
| Database Mail | Configured on the Central SQL Server instance (for email reports) |

### Application Server

| Component | Requirement |
|---|---|
| .NET Runtime | .NET 10.0 (ASP.NET Core Runtime for Web; .NET Runtime for Worker Service) |
| OS | Windows Server 2016 or later |
| Web Server | IIS 10+ with ASP.NET Core Module, or Kestrel (self-hosted) |
| Memory | 512 MB minimum; 1 GB recommended |

### SQL Permissions Required

The service account used by SqlSync must have the following permissions:

| Server | Permission | Purpose |
|---|---|---|
| Primary Replica | `VIEW SERVER STATE` | Query `sys.dm_hadr_availability_replica_states` |
| Primary Replica | `VIEW ANY DEFINITION` | Read login definitions, hashed passwords and server permissions |
| Secondary Replica(s) | `sysadmin` | Create logins, jobs (`sp_add_job`), operators, alerts |
| Central DB Server | `db_owner` on `SqlSyncDb` | Read/write all sync metadata tables |

> **Warning:** The secondary replicas require `sysadmin` because SQL Server Agent stored procedures (`sp_add_job`, `sp_add_operator`, etc.) require elevated permissions that cannot be granted more granularly. Restrict network access to the service account accordingly.

## 3. Installation & Initial Setup

### Step 1: Create the Central Database

Run the provided script on the SQL Server instance that will host the `SqlSyncDb` database:

```sql
-- Run on your designated Central SQL Server instance
-- Script: 01_CreateCentralDb.sql
```

This script creates the `SqlSyncDb` database and all 9 required tables: `SqlInstances`, `SyncGroups`, `SyncGroupMembers`, `SyncConfiguration`, `SyncHistory`, `SyncHistoryDetail`, `EmailReportConfiguration`, `EmailReportHistory`, `AgRoleMismatchLog`.

### Step 1b: Create Authentication Tables

Run the authentication script on the same database:

```sql
-- Run on the same Central SQL Server instance
-- Script: db/02_CreateAuthTables.sql
```

This script creates the tables required for cookie-based authentication and user management. The web app then creates a default administrator account the first time it starts, if `DefaultAdmin:Password` is set in the web app’s settings file. Choose that password before the first start:

- **Username:** `admin`
- **Password:** the `DefaultAdmin:Password` value you set

> **Important:** Change the default admin password immediately after first login. Navigate to the user menu at the bottom of the sidebar and click **Change Password**.

### Step 1c: Create the Mismatch Alert Table

Run the mismatch alert script on the same database, after the first two scripts:

```sql
-- Run on the same Central SQL Server instance
-- Script: db/03_CreateMismatchAlertConfig.sql
```

This script creates the `MismatchAlertConfig` table, which stores who receives AG role mismatch emails. After the web app is running, a SysAdmin manages the recipients under **Mismatch Alerts** in the sidebar. When upgrading an older installation that does not have this table, run this script as well. It copies the recipients from the first enabled email report configuration.

### Step 2: Configure appsettings.json

Edit `appsettings.json` for both `SqlSync.Web` and `SqlSync.WorkerService`. At minimum, set the connection string to the central database:

```json
{
  "ConnectionStrings": {
    "CentralDb": "Server=CENTRAL-SQL;Database=SqlSyncDb;Integrated Security=True;Encrypt=True;TrustServerCertificate=False;"
  },
  "AgRoleCheck": {
    "IntervalMinutes": 5
  }
}
```

See [Section 14](#14-appsettingsjson-reference) for the full configuration reference.

### Step 3: Deploy SqlSync.Web

**Option A — IIS:**

1. Publish the `SqlSync.Web` project: `dotnet publish -c Release -o C:\inetpub\sqlsync`
2. Create a new IIS site pointing to the publish output folder
3. Set the Application Pool to **No Managed Code**, identity to your service account
4. Ensure the ASP.NET Core Hosting Bundle is installed on the IIS server

**Option B — Kestrel (development/testing):**

```bat
cd SqlSync.Web
dotnet run
# Default URL: http://localhost:5000
```

### Step 4: Install the Windows Service

From an elevated command prompt on the server where the worker will run:

```bat
sc create "SqlSyncWorker" binPath= "C:\Services\SqlSync.WorkerService\SqlSync.WorkerService.exe" start= auto DisplayName= "SqlSync Synchronization Service"
sc description "SqlSyncWorker" "Synchronizes SQL Server instance-level objects across Always On AG nodes."
sc config "SqlSyncWorker" obj= "DOMAIN\svc-sqlsync" password= "YourServiceAccountPassword"
sc start "SqlSyncWorker"
```

Verify the service is running:

```bat
sc query "SqlSyncWorker"
```

### Step 5: Configure Database Mail on the Central SQL Server

SqlSync uses SQL Server Database Mail (`sp_send_dbmail`) to send email reports and alerts. Before enabling email features:

1. In SSMS, navigate to **Management > Database Mail**
2. Run the Database Mail Configuration Wizard
3. Create a mail profile (e.g., `SqlSyncMail`) and associate an SMTP account
4. Grant the SqlSync service account (or `SqlSyncDb` database users) access to the profile
5. Test with:

```sql
EXEC msdb.dbo.sp_send_dbmail
    @profile_name = 'SqlSyncMail',
    @recipients = 'dba@yourdomain.com',
    @subject = 'Database Mail Test',
    @body = 'Database Mail is working.';
```

Enter the profile name in the Email Report Configuration page within SqlSync.

### 3.6 Deployment to Windows Server 2022

This section covers the end-to-end procedure to deploy both `SqlSync.Web` and `SqlSync.WorkerService` onto a Windows Server 2022 host.

#### 3.6.1 Prerequisites on Windows Server 2022

**Install .NET 10.0**

Download and install the **ASP.NET Core Hosting Bundle** (which includes both the ASP.NET Core Runtime and the .NET Runtime, plus the IIS integration module) from the official .NET download page. This single installer covers both projects.

- Runtime required: .NET 10.0
- Hosting Bundle is required for IIS; the standalone .NET Runtime is sufficient if running the Worker Service only

After installation, confirm with:

```bat
dotnet --list-runtimes
```

**Install IIS (for SqlSync.Web)**

Open **Server Manager > Add Roles and Features** and enable:

- Web Server (IIS)
   - Common HTTP Features: Static Content, Default Document, Directory Browsing, HTTP Errors
   - Application Development: ASP.NET 4.x (optional), but the ASP.NET Core Module is added by the Hosting Bundle above

> **Important:** Install the ASP.NET Core Hosting Bundle **after** IIS is enabled. The Hosting Bundle installer detects IIS and registers the ASP.NET Core Module automatically. If you install it before IIS, re-run the installer and choose **Repair**.

**Verify the ASP.NET Core Module is registered:**

```text
%windir%\system32\inetsrv\appcmd.exe list module AspNetCoreModuleV2
```

#### 3.6.2 Publish from Your Development Machine

Run the following commands from the solution root on your developer workstation. Use `Release` configuration and target `win-x64`.

**Publish SqlSync.Web:**

```bat
dotnet publish SqlSync\src\SqlSync.Web\SqlSync.Web.csproj ^
  -c Release ^
  -r win-x64 ^
  --self-contained false ^
  -o .\publish\SqlSync.Web
```

**Publish SqlSync.WorkerService:**

```bat
dotnet publish SqlSync\src\SqlSync.WorkerService\SqlSync.WorkerService.csproj ^
  -c Release ^
  -r win-x64 ^
  --self-contained false ^
  -o .\publish\SqlSync.WorkerService
```

> **Self-contained vs framework-dependent:** The commands above produce framework-dependent deployments (smaller output, requires .NET 10 installed on the server). If you prefer a single self-contained executable with no runtime dependency, add `--self-contained true` and remove the need to pre-install .NET on the server.

#### 3.6.3 Copy Files to the Server

Transfer the publish output to the server. Suggested target paths:

| Component | Server Path |
|---|---|
| SqlSync.Web | `C:\Apps\SqlSync.Web\` |
| SqlSync.WorkerService | `C:\Apps\SqlSync.WorkerService\` |

Use a file copy method appropriate to your environment (robocopy, SFTP, shared drive, CI/CD artifact deploy, etc.):

```powershell
robocopy .\publish\SqlSync.Web         \\SERVER\C$\Apps\SqlSync.Web         /E /PURGE /XF appsettings.Local.json
robocopy .\publish\SqlSync.WorkerService \\SERVER\C$\Apps\SqlSync.WorkerService /E /PURGE /XF appsettings.Local.json
```

#### 3.6.4 Configure appsettings.json on the Server

Edit both `appsettings.json` files on the server with the correct production values. Do **not** leave the placeholder connection string from the development build.

**`C:\Apps\SqlSync.Web\appsettings.json`:**

```json
{
  "ConnectionStrings": {
    "CentralDb": "Server=YOUR_CENTRAL_SQL_SERVER;Database=SqlSyncDb;Integrated Security=True;Encrypt=True;TrustServerCertificate=False;"
  },
  "EmailReport": {
    "WebAppBaseUrl": "http://your-server-hostname-or-ip"
  },
  "AgRoleCheck": {
    "IntervalMinutes": 5
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning"
    }
  },
  "AllowedHosts": "*"
}
```

**`C:\Apps\SqlSync.WorkerService\appsettings.json`:**

```json
{
  "ConnectionStrings": {
    "CentralDb": "Server=YOUR_CENTRAL_SQL_SERVER;Database=SqlSyncDb;Integrated Security=True;Encrypt=True;TrustServerCertificate=False;"
  },
  "EmailReport": {
    "WebAppBaseUrl": "http://your-server-hostname-or-ip",
    "DefaultMailProfile": "Default",
    "DefaultSubjectPrefix": "[SqlSync]"
  },
  "AgRoleCheck": {
    "IntervalMinutes": 5
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.Hosting.Lifetime": "Information"
    }
  }
}
```

> **Security note:** Use Windows Integrated Security (`Integrated Security=True`) wherever possible so that no credentials appear in the config file. If SQL authentication is required, store the connection string in a Windows environment variable or in the Windows Credential Manager rather than in plain text.

#### 3.6.5 Deploy SqlSync.Web to IIS

All steps below are performed on the Windows Server 2022 host.

**Step 1 — Create an Application Pool**

Open **IIS Manager** (`inetmgr`) and create a new Application Pool:

| Setting | Value |
|---|---|
| Name | `SqlSyncAppPool` |
| .NET CLR Version | No Managed Code |
| Managed Pipeline Mode | Integrated |
| Identity | Domain service account (e.g., `DOMAIN\svc-sqlsync`) |

From the Application Pools list, right-click `SqlSyncAppPool` > **Advanced Settings** > set **Start Mode** to `AlwaysRunning` for faster first-request warm-up.

**Step 2 — Create the IIS Website**

Right-click **Sites** > **Add Website**:

| Setting | Value |
|---|---|
| Site name | `SqlSync` |
| Application pool | `SqlSyncAppPool` |
| Physical path | `C:\Apps\SqlSync.Web` |
| Binding type | `http` (or `https` with a certificate) |
| Port | `80` (or `443` for HTTPS) |

**Step 3 — Verify web.config**

The publish output includes a `web.config`. Confirm it is present at `C:\Apps\SqlSync.Web\web.config` and contains:

```xml
<?xml version="1.0" encoding="utf-8"?>
<configuration>
  <location path="." inheritInChildApplications="false">
    <system.webServer>
      <handlers>
        <add name="aspNetCore" path="*" verb="*"
             modules="AspNetCoreModuleV2" resourceType="Unspecified" />
      </handlers>
      <aspNetCore processPath="dotnet"
                  arguments=".\SqlSync.Web.dll"
                  stdoutLogEnabled="false"
                  stdoutLogFile=".\logs\stdout"
                  hostingModel="inprocess" />
    </system.webServer>
  </location>
</configuration>
```

If `web.config` is missing (e.g., deploy was done without the IIS module target), add the file above manually.

**Step 4 — Set NTFS Permissions**

Grant the Application Pool identity read and execute permissions on the site folder:

```text
icacls "C:\Apps\SqlSync.Web" /grant "IIS AppPool\SqlSyncAppPool:(OI)(CI)RX" /T
```

**Step 5 — Browse and Verify**

Open a browser on the server and navigate to `http://localhost/`. The SqlSync Dashboard should load. If you receive a 502 or 500 error, enable stdout logging temporarily:

```text
stdoutLogEnabled="true"
```

Then check `C:\Apps\SqlSync.Web\logs\stdout_*.log` for the startup error.

#### 3.6.6 Install SqlSync.WorkerService as a Windows Service

Open an **elevated PowerShell** prompt on the server.

**Create the service:**

```powershell
New-Service -Name "SqlSyncWorker" `
            -BinaryPathName "C:\Apps\SqlSync.WorkerService\SqlSync.WorkerService.exe" `
            -DisplayName "SqlSync Synchronization Service" `
            -Description "Synchronizes SQL Server instance-level objects across Always On AG nodes." `
            -StartupType Automatic
```

**Configure the service account** (domain service account recommended):

```powershell
sc.exe config SqlSyncWorker obj= "DOMAIN\svc-sqlsync" password= "ServiceAccountPassword"
```

**Configure automatic restart on failure** (recommended for production):

```powershell
sc.exe failure SqlSyncWorker reset= 86400 actions= restart/5000/restart/10000/restart/30000
```

This restarts the service after 5 s, 10 s, and 30 s on the first, second, and third failures respectively, and resets the failure counter after 24 hours.

**Start the service:**

```powershell
Start-Service -Name "SqlSyncWorker"
```

**Verify it is running:**

```powershell
Get-Service -Name "SqlSyncWorker"
```

Expected output:

```text
Status   Name               DisplayName
------   ----               -----------
Running  SqlSyncWorker      SqlSync Synchronization Service
```

#### 3.6.7 Configure Windows Firewall

If the server's firewall is active, allow inbound HTTP/HTTPS traffic to the web portal:

```powershell
# HTTP
New-NetFirewallRule -DisplayName "SqlSync Web HTTP" `
    -Direction Inbound -Protocol TCP -LocalPort 80 -Action Allow

# HTTPS (if using TLS)
New-NetFirewallRule -DisplayName "SqlSync Web HTTPS" `
    -Direction Inbound -Protocol TCP -LocalPort 443 -Action Allow
```

SQL Server connectivity (port 1433 outbound) is required from this server to each registered SQL Server instance. Confirm no outbound firewall rule blocks TCP 1433.

#### 3.6.8 Configure HTTPS with a TLS Certificate (Recommended for Production)

**Option A — Use an existing certificate in the Windows Certificate Store:**

1. In IIS Manager, select the `SqlSync` site > **Bindings** > **Add**
2. Type: `https`, Port: `443`
3. Select the certificate from the store
4. Click **OK**

**Option B — Self-signed certificate (testing/internal only):**

```powershell
$cert = New-SelfSignedCertificate -DnsName "sqlsync.yourdomain.com" `
    -CertStoreLocation "cert:\LocalMachine\My"
```

Then bind the certificate in IIS as described in Option A.

Update `WebAppBaseUrl` in `appsettings.json` to use `https://` after switching the binding.

#### 3.6.9 Deployment Verification Checklist

After completing all steps, verify the following:

| Check | How to Verify |
|---|---|
| .NET 10 runtime installed | `dotnet --list-runtimes` — should list `Microsoft.AspNetCore.App 10.0.x` |
| IIS ASP.NET Core Module registered | `appcmd list module AspNetCoreModuleV2` returns an entry |
| Web portal accessible | Browse to `http://your-server/` — Dashboard loads |
| No IIS 502/500 error | If error, check `C:\Apps\SqlSync.Web\logs\stdout_*.log` |
| Worker Service running | `Get-Service SqlSyncWorker` shows `Running` |
| Worker Service connects to DB | Event Viewer > Application — no connection errors from `SqlSync.WorkerService` source |
| Sync group runs successfully | After setup, click **Sync Now** and confirm History shows `Success` |
| Email reports working | Click **Test DB Mail** in Reports page |
| Firewall allows web traffic | Browse from a remote client to the portal URL |

#### 3.6.10 Updating an Existing Deployment

To deploy a new version of SqlSync:

1. **Stop the Worker Service:**

```powershell
Stop-Service -Name "SqlSyncWorker"
```

2. **Stop the IIS site (optional but recommended to release file locks):**

```text
%windir%\system32\inetsrv\appcmd.exe stop site "SqlSync"
```

3. **Publish new binaries** from your dev machine (same commands as Section 3.6.2).
4. **Copy new files to the server**, overwriting the existing deployment folder.
5. **Preserve** **`appsettings.json`** — do not overwrite the production config with the development version. Either exclude it from the copy or restore it after.
6. **Restart the IIS site:**

```text
%windir%\system32\inetsrv\appcmd.exe start site "SqlSync"
```

7. **Start the Worker Service:**

```powershell
Start-Service -Name "SqlSyncWorker"
```

8. **Verify** using the checklist in Section 3.6.9.

## 4. Getting Started — First Sync (Quick Start)

Follow these steps to complete your first synchronization after installation.

**Step 1: Open the Web Portal**

Navigate to the SqlSync web URL (e.g., `http://sqlsync-server/`). You will be presented with the **Login** page. Sign in with the default admin credentials (`admin` / the `DefaultAdmin:Password` value you set) or your assigned user account. The Dashboard will display with no instances or sync groups configured.

**Step 2: Add the Primary Instance**

1. Click **Instances** in the navigation bar
2. Click **Add Instance**
3. Enter the server name (e.g., `SQL-NODE1` or `SQL-NODE1\INSTANCE`)
4. Set **Role** to `Primary`
5. Choose how SqlSync signs in to that server: **SQL Server login** (enter the login after `User Id=` in the connection string, and its password in the password box) or **Windows account** (no login or password)
6. Enter a description (optional)
7. Click **Test Connection** to verify connectivity, then click **Save**

**Step 3: Add Secondary Instance(s)**

Repeat Step 2 for each secondary AG node, setting **Role** to `Secondary`.

**Step 4: Create a Sync Group**

1. Click **Sync Groups** in the navigation bar
2. Click **Create Sync Group**
3. Enter a name (e.g., `AG1-Sync`)
4. Select the **Primary Instance** you added in Step 2
5. Select one or more **Secondary Instances**
6. Configure sync options (or accept defaults — all object types enabled, 60-minute interval)
7. Click **Save**

**Step 5: Run Validation**

1. From the Sync Groups list, click **Validate** next to your new group and choose **Objects SqlSync can sync**
2. Review the diff view — it shows objects present on the primary but missing or different on each secondary
3. No changes are applied at this stage

**Step 6: Run the First Sync**

1. From the Sync Groups list or Dashboard, click **Sync Now** next to your group
2. A sync run is triggered immediately, independent of the schedule
3. Wait for the page to confirm the sync has been queued or completed

**Step 7: Check Sync History**

1. Click **History** in the navigation bar
2. Find the sync run for your group
3. Click **Details** to see item-level results — each login, job, operator, etc. that was created, updated or failed

## 5. Web Portal User Guide

### 5.1 Dashboard

**Purpose:** Provides an at-a-glance view of the system's health and recent activity.

**Navigation:** Click the SqlSync logo or **Home** link. The sidebar also includes **User Management** (visible to SysAdmin users only) and displays the logged-in user's name with a **Logout** link at the bottom. **Help** in the sidebar explains every screen. The question mark next to a page title opens the help for that page.

```text
+-------------------------------------------------------+
|  SqlSync Dashboard                                    |
+------------------+------------------+----------------+
|  AG Role Status  |  Sync Groups     |  Recent Syncs  |
|  [OK] / [ALERT]  |  Active: 3       |  Last: 2m ago  |
|                  |  Paused: 0       |  Status: OK    |
+------------------+------------------+----------------+
|  Role Mismatch Badge (shown if mismatches detected)   |
+-------------------------------------------------------+
|  Recent Sync History (last 10 runs)                   |
+-------------------------------------------------------+
```

**Key elements:**

| Element | Description |
|---|---|
| AG Role Status | Shows a green OK badge or red ALERT badge if any registered instance has a role mismatch with its live AG state |
| Sync Groups panel | Count of active and paused sync groups |
| Recent History | Last 10 sync runs with status (Success / Failure / Skipped) |
| Role Mismatch Badge | Appears when an instance's stored Role differs from the live AG role; links to the Mismatch Log |

### 5.2 Instances

**Purpose:** Register and manage all SQL Server instances that participate in synchronization.

**Navigation:** Click **Instances** in the top navigation bar.

> **Access:** The Instances page is restricted to users with the **SysAdmin** role.

#### Instance List

Displays all registered instances in a table with columns: Name, Role, Description, Last Checked, Status, and Actions.

**Actions available per instance:**

| Action | Description |
|---|---|
| Edit | Modify instance name, role, or description |
| Delete | Remove the instance (only if not assigned to any sync group) |
| Test Connection | Attempts a live connection and reports success or error |
| Fix Role | Queries the live AG state and updates the stored Role to match — one-click resolution for role mismatches |

#### Add / Edit Instance Fields

| Field | Description |
|---|---|
| Server Name | SQL Server instance name in `SERVER` or `SERVER\INSTANCE` format |
| Role | `Primary` or `Secondary` — must match the actual AG role |
| Sign In to SQL Server With | **SQL Server login**, or **Windows account**, which uses the accounts that the website and the Worker service run under. Both accounts need `sysadmin` (or equivalent) on the server |
| Connection String | Filled in from the server name when you add an instance. You can change it |
| Password | Password of the SQL Server login. Hidden for a Windows account |
| Description | Optional free-text label |

> **Note:** The Role field determines which instances are used as sync sources. Only instances with `Role = Primary` serve as the data source for a sync group. Setting this incorrectly will either prevent syncs from running or sync data in the wrong direction.

### 5.3 Sync Groups

**Purpose:** Define which primary instance syncs to which secondary instances, and how.

**Navigation:** Click **Sync Groups** in the navigation bar.

#### Sync Group List

Displays all sync groups with: Name, Primary Instance, Member Count, Last Sync, Next Scheduled Sync, Status, and Actions.

#### Create / Edit Sync Group Fields

| Field | Description |
|---|---|
| Group Name | Descriptive name (e.g., `AG1-Production-Sync`) |
| Primary Instance | The AG node acting as the synchronization source |
| Secondary Instances | Multi-select list of target nodes |
| Enabled | Toggle to enable or pause automated scheduled syncs |

#### Sync Configuration Options

Click **Configure** on any group to open the detailed sync settings. See [Section 6](#6-sync-configuration-reference) for a full field reference.

### 5.4 Validation (Diff View)

**Purpose:** Compare the primary with each secondary without applying any changes.

**Navigation:** Sync Groups list or Dashboard > **Validate** button next to a group, then choose one of the two options. Tabs on the results page switch between them.

- **Objects SqlSync can sync:** What a sync would create or change.
- **Objects SqlSync does not sync:** Differences you must fix by hand.

**URL pattern:** `/Sync/Validate?groupId={groupId}`, with `&notSynced=true` for the second option

```text
+--------------------------------------------------+
|  Validation: AG1-Sync                            |
+--------------------------------------------------+
|  Logins     | Missing on SQL-NODE2: 4            |
|             | [sa_app]  [ReportUser]  [ETL_Job]  |
+--------------------------------------------------+
|  Server     | Missing on SQL-NODE2: 1            |
|  Roles      | [DataAdmin]                        |
+--------------------------------------------------+
|  Jobs       | Missing on SQL-NODE3: 2            |
|             | [Nightly Rebuild] [Log Backup]     |
+--------------------------------------------------+
|  Linked     | Missing on SQL-NODE2: 1            |
|  Servers    | [REPORTING_SERVER]                 |
|             | Differs on SQL-NODE3: 1            |
|             | [DATA_WAREHOUSE]                   |
+--------------------------------------------------+
|  No sync alerts found on SQL-NODE2               |
+--------------------------------------------------+
```

Each section shows the object type, which secondary is missing it, and the object name. Linked server validation reports three statuses: **Missing** (exists on primary but not secondary), **Differs** (exists on both but configuration does not match), and **InSync** (matches). The page also shows custom messages, alerts, proxies and Database Mail. No write operations are performed. Use this page to audit the state of your secondaries at any time.

The second option compares certificates, server settings (sp_configure), server triggers, credentials that no proxy uses, and permissions of the public role. SqlSync never copies these. Settings and public permissions are listed only when they differ.

### 5.5 Sync Now (Manual Sync)

**Purpose:** Trigger an immediate sync for a group, outside the scheduled interval.

**How to use:** On the Sync Groups list or the Dashboard, click the **Sync Now** button next to a group. The sync runs asynchronously. Refresh the Sync History page to see results.

> **Note:** Manual syncs run the same full sync pipeline as scheduled syncs — all enabled object types are processed in order: Logins, Server Roles, Custom Messages with Database Mail and Proxies, Operators, Alerts, Jobs, Linked Servers.

### 5.6 Sync History

**Purpose:** Audit log of every sync run.

**Navigation:** Click **History** in the navigation bar.

#### History List

Paginated table with columns: Sync Group, Start Time, End Time, Duration, Status, Objects Synced, Errors.

#### History Detail

Click **Details** on any row to see item-level results:

| Column | Description |
|---|---|
| Object Type | Login / ServerRole / Permission / SupportObjects (messages, Database Mail, proxies) / Operator / Alert / Job / LinkedServer |
| Object Name | The specific object that was processed |
| Target Instance | Which secondary was the target |
| Action | Created / Updated / Skipped / Failed |
| Message | What was done, or the error if the action was Failed |

### 5.7 Email Reports

**Purpose:** Configure, preview, and manually trigger email reports for each sync group.

**Navigation:** Click **Reports** in the navigation bar.

#### Configuration Fields

| Field | Description |
|---|---|
| Enabled | Master toggle for all email reports for this group |
| To Addresses | Semicolon-separated recipient list |
| Cc Addresses | Optional CC recipients |
| Mail Profile Name | SQL Server Database Mail profile to use (must exist on Central SQL Server) |
| Send After Sync | `Always` — send after every sync; `OnFailure` — only when errors occur |
| Daily Summary Enabled | Send a daily summary email |
| Daily Summary Time | Time of day to send the daily summary (e.g., `07:00`), in the Worker server's local time. It is sent once a day, at or shortly after this time. |

#### Actions

| Action | Description |
|---|---|
| Save | Save email configuration changes |
| Preview | Render the email HTML in the browser without sending |
| Send Now | Send the most recent sync report immediately (on-demand) |
| Test DB Mail | Send a test email to verify Database Mail is working |

### 5.8 AG Role Mismatch Log

> **Access:** The Mismatch Log is restricted to users with the **SysAdmin** role.

**Purpose:** History of detected AG role mismatches — when the stored Role in SqlSync did not match the live AG role detected via `sys.dm_hadr_availability_replica_states`.

**Navigation:** Instances > **Mismatch Log** (or via the Dashboard alert badge).

**URL:** `/instances/mismatches`

Columns: Instance Name, Expected Role, Detected Role, Detected At, Resolved At, Resolved By.

Use this log to audit failover events and confirm when mismatches were resolved.

## 6. Sync Configuration Reference

Access via **Sync Groups > Configure**.

| Field | Type | Default | Description |
|---|---|---|---|
| `SyncLogins` | Boolean | `true` | Synchronize SQL and Windows logins, including SIDs and hashed passwords |
| `SyncServerRoles` | Boolean | `true` | Synchronize user-defined server roles, role membership and direct server permissions |
| `SyncOperators` | Boolean | `true` | Synchronize SQL Agent Operators |
| `SyncDatabaseMail` | Boolean | `true` | Synchronize custom messages, Database Mail, and SQL Agent proxies with their credentials, all or none |
| `SyncAlerts` | Boolean | `true` | Synchronize SQL Agent Alerts, including performance and WMI alerts |
| `SyncJobs` | Boolean | `true` | Synchronize SQL Agent Jobs (created disabled on secondaries) |
| `SyncLinkedServers` | Boolean | `true` | Synchronize Linked Server definitions from primary to secondary. Password-based login mappings cannot be transferred (SQL Server does not expose them). A linked server is dropped and re-created on the secondary only when its connection definition differs from the primary; any manual login mappings on it are then lost. |
| `IntervalMinutes` | Integer | `60` | How often the Worker Service runs scheduled syncs for this group |
| `ExcludeLoginList` | JSON Array | `[]` | Logins to exclude from login, server role and permission sync. Example: `["ReportingUser","OldAppLogin"]` |
| `ExcludeJobList` | JSON Array | `[]` | Jobs to exclude from sync. Example: `["Temp Rebuild Job","Dev Only Job"]` |

**ExcludeLoginList example:**

```json
["sa_legacy", "TestLogin", "DOMAIN\\ServiceAccount2"]
```

**ExcludeJobList example:**

```json
["Adhoc Index Rebuild", "Dev Only Maintenance"]
```

> **Note:** The system automatically excludes built-in logins regardless of the `ExcludeLoginList` setting. See [Section 11](#11-sync-technical-reference) for the full built-in exclusion list.

## 7. Always On Failover Handling

### What Happens During a Failover

When an AG failover occurs:

1. The old primary node becomes a secondary
2. The old secondary node becomes the new primary
3. SqlSync's stored `Role` values in the `SqlInstances` table no longer match reality

### How the System Detects It

The Worker Service periodically queries each registered instance using:

```sql
SELECT role_desc
FROM sys.dm_hadr_availability_replica_states
WHERE is_local = 1;
```

If the detected role differs from the stored `Role`, a mismatch is recorded in `AgRoleMismatchLog` and the Dashboard shows the red alert badge.

### Automatic Sync Suspension

Before each scheduled or manual sync, SqlSync checks two things about the source instance: its **Role** in SqlSync, and its live AG role on the server. If either one is not Primary, nothing is copied and the run is recorded as **Skipped** with the reason. For example:

> `Source instance 'SQL-NODE1' is set as Primary, but its live AG role is SECONDARY. Sync skipped — possible failover.`

This prevents the system from syncing data in the wrong direction after a failover.

- If the live role cannot be read, for example because the server is down or the login lacks `VIEW SERVER STATE`, the run is recorded as **Failed** and nothing is copied.
- The Worker Service never syncs a standalone instance (not in an AG). Only Sync Now does, based on its **Role** in SqlSync alone.
- If the source is in several AGs, it counts as Primary while it is primary for at least one of them. After a failover of only some AGs, check the direction yourself.
- A secondary that turns out to be the same server as the source is not synced. Register each server by its own name, not by the AG listener.

### Post-Failover Administrator Steps

After confirming a failover has occurred:

**Step 1:** Verify the failover was intentional. Check the SQL Server error log or AG dashboard in SSMS.

**Step 2:** In SqlSync, navigate to **Instances**. Identify the old primary (now secondary).

**Step 3:** Edit the old primary instance. Change its **Role** to `Secondary`. Save.

**Step 4:** Edit the new primary instance. Change its **Role** to `Primary`. Save. *(Alternatively, use the* ***Fix Role*** *button — it queries the live AG state and updates the role automatically.)*

**Step 5:** On the new primary, enable the SQL Agent jobs that should run there. SqlSync keeps jobs disabled on secondaries, so they are all disabled after a failover. Use the job list on the old primary to see which ones were enabled.

> **Important:** Do this before Step 6. Once sync runs in the new direction, it disables the jobs on the old primary, and that list is no longer available there. The jobs it switched off are then listed in the sync history as "Disabled job on secondary".

**Step 6:** Navigate to **Sync Groups**. Edit each affected sync group. Change the **Primary Instance** to the newly promoted node. Save.

**Step 7:** Sync resumes automatically on the next scheduled interval, or click **Sync Now** to sync immediately.

### The Fix Role Button

The **Fix Role** button on the Instances page queries `sys.dm_hadr_availability_replica_states` on the instance and updates the stored `Role` to match the live state — resolving the mismatch in one click. After clicking Fix Role, verify the Sync Group's Primary Instance assignment is also updated.

### Mismatch Alert Emails

When a role mismatch is detected, SqlSync emails every enabled recipient on the **Mismatch Alerts** page in the sidebar (SysAdmin only). These recipients are separate from the per-group addresses under **Reports**. The email lists each mismatched instance, its configured role, and its actual AG role. SqlSync sends one email when the mismatch is detected and one when it is resolved. It does not send daily reminders, so check the **Mismatch Log** for mismatches that are still open. If no recipient is enabled, no email is sent, but the mismatch still appears in the log.

## 8. Email Report Reference

### Report Types

| Type | Trigger | Description |
|---|---|---|
| `AfterSync` | After each sync run completes | HTML summary of all objects synced, created, or failed |
| `DailySummary` | Scheduled time each day | Aggregated summary of all sync runs in the past 24 hours |
| `OnDemand` | Admin clicks Send Now | Sends the most recent sync report immediately |
| `MismatchAlert` | Once when a mismatch is detected and once when it is resolved | Lists the affected instances and their roles; sent to the Mismatch Alerts recipients, not the group’s |

### Configuration Fields

See [Section 5.7](#57-email-reports) for the full field list with descriptions.

### Enabling and Disabling Reports

Reports are configured per sync group. Navigate to **Reports**, select or find the group, and toggle **Enabled** on or off. The AfterSync and DailySummary reports can be enabled or disabled independently. MismatchAlert emails are not set per group; manage their recipients on the Mismatch Alerts page.

### Previewing Without Sending

Click **Preview** on the Reports page for a group. The email HTML renders in the browser. This is useful for verifying formatting and content before enabling automated sends.

### Sending On Demand

Click **Send Now** on the Reports page. The most recent sync history for the group is compiled into an HTML report and sent immediately via `sp_send_dbmail`.

### Sample Email Layout

```text
Subject: [SqlSync] AG1-Sync — Sync Report — 2026-03-14 07:00

SqlSync Synchronization Report
Group: AG1-Sync
Run Time: 2026-03-14 06:58:03
Duration: 42 seconds
Status: SUCCESS

LOGINS: 3 created, 0 updated, 0 failed
SERVER ROLES: 0 changes
OPERATORS: 1 created
ALERTS: 0 changes
JOBS: 2 created (disabled), 0 failed

Details:
[Login]  ETL_User          → SQL-NODE2  Created
[Login]  AppService        → SQL-NODE2  Created
[Job]    Nightly Rebuild   → SQL-NODE2  Created (Disabled)
```

### Database Mail Test

On the Reports page, click **Test DB Mail** to send a test message. If it fails, verify:

- The `MailProfileName` exactly matches the profile name in `msdb.dbo.sysmail_profile`
- The SQL Agent service account has access to the Database Mail profile
- Database Mail is enabled: `SELECT * FROM sys.configurations WHERE name = 'Database Mail XPs'`

## 9. Authentication & User Management

SqlSync supports two ways to sign in: a username and password kept in SqlSync, and a Windows account that is registered, or that belongs to a registered Active Directory (AD) group. All users must sign in before accessing the application.

### 9.1 Logging In

Navigate to the SqlSync URL. If you are not authenticated, you are redirected to the **Login** page. Enter your username and password to proceed.

If AD sign-in is set up, SqlSync detects your Windows account and signs you in without this page. If your account is not registered, this page opens with a message, and you can sign in with a username and password. To use a username and password instead, click **Logout** first.

**Default administrator account (created when the web app first starts):**

| Field | Value |
|---|---|
| Username | `admin` |
| Password | the `DefaultAdmin:Password` value you set |

> **Important:** Change the default password immediately after the first login.

### 9.2 Roles

SqlSync has two roles:

| Role | Description |
|---|---|
| **SysAdmin** | Full access to all features, all Sync Groups, user management, Instances page, and Mismatch Log |
| **User** | Can only view, edit, sync, and validate the Sync Groups explicitly assigned to their account. Can change their own password, unless they sign in through AD. Cannot access Instances, Mismatch Log, or User Management. |

### 9.3 Changing Your Password

1. Click your username displayed at the bottom of the sidebar
2. Select **Change Password**
3. Enter your current password and the new password (twice to confirm)
4. Click **Save**

All users with a SqlSync password (SysAdmin and User) can change it at any time. AD users change their password in Windows.

### 9.4 User Management (SysAdmin Only)

**Navigation:** Click **User Management** in the sidebar (visible only to SysAdmin users).

#### User List

Displays all user accounts with columns: Username, Display Name, Sign-in (password, AD user or AD group), Role, Status, Last Login, and Actions.

#### Creating a User

1. Click **Create User**
2. Enter a username, initial password, and select a role (`SysAdmin` or `User`)
3. Click **Save**

#### Adding an AD User or Group

1. Click **Add AD User or Group**
2. Enter the name as `DOMAIN\User` or `DOMAIN\Group`, a display name, and a role
3. Click **Add**
4. For the `User` role, select the sync groups that the user or the group's members may use, then click **Save Changes**

The user can then sign in with their Windows account. For a group, so can every member, including members of groups inside it. Someone who matches several records gets the highest role and the sync groups of all of them. If a member without a record of their own creates a sync group, the whole AD group can use it.

The web server must first be prepared:

- It is joined to the domain.
- Windows Authentication is installed and turned on for the site in IIS, and Anonymous Authentication stays on. A site started with `dotnet run` needs no such setting.
- When updating from an earlier version, `db/02_CreateAuthTables.sql` was run again on the central database.
- Browsers treat the SqlSync address as a Local intranet site. Otherwise they ask for the Windows username and password.

> **Important:** Keep at least one SysAdmin with a password, in case Active Directory is unavailable.

#### Editing a User

1. Click **Edit** next to the user
2. Update the role or reset the password
3. Assign or remove **Sync Group access** — this controls which Sync Groups the user can see and operate on (applies to the `User` role; SysAdmin users always see all groups)
4. Click **Save**

#### Deleting a User

Click **Delete** next to the user. A confirmation prompt is displayed. The default `admin` account cannot be deleted.

### 9.5 Sync Group Access Control

When a user with the `User` role logs in, they see only the Sync Groups that a SysAdmin has assigned to them. This applies to:

- The Dashboard (only assigned groups appear)
- The Sync Groups list
- Sync History (filtered to assigned groups)
- Validation and Sync Now actions

SysAdmin users always see all Sync Groups regardless of assignment.

### 9.6 Access Denied Page

If a user attempts to navigate to a page they are not authorized to access (e.g., a `User` navigating to `/instances`), they are shown the **Access Denied** page with a message explaining that they do not have permission.

### 9.7 Authentication Pages Reference

| Page | URL | Description |
|---|---|---|
| Login | `/Account/Login` | Cookie-based login form |
| Windows sign-in | `/Account/WindowsLogin` | Signs in with the Windows account; opened automatically |
| Change Password | `/Account/ChangePassword` | Change the current user's password |
| Access Denied | `/Account/AccessDenied` | Shown when a user lacks permission |
| User Management (Index) | `/Users` | List all users (SysAdmin only) |
| User Management (Create) | `/Users/Create` | Create a new user (SysAdmin only) |
| User Management (Add AD User or Group) | `/Users/CreateAdAccount` | Register an AD user or group (SysAdmin only) |
| User Management (Edit) | `/Users/Edit/{id}` | Edit user, role, and group assignments (SysAdmin only) |

## 10. Security Guide

### Service Account Permissions

Follow the least-privilege principle. Use a dedicated domain service account (e.g., `DOMAIN\svc-sqlsync`).

#### On Each Primary Replica

```sql
USE master;
CREATE LOGIN [DOMAIN\svc-sqlsync] FROM WINDOWS;
GRANT VIEW SERVER STATE TO [DOMAIN\svc-sqlsync];
GRANT VIEW ANY DEFINITION TO [DOMAIN\svc-sqlsync];
```

#### On Each Secondary Replica

```sql
-- sysadmin required for sp_add_job, sp_add_login, sp_add_operator, etc.
USE master;
CREATE LOGIN [DOMAIN\svc-sqlsync] FROM WINDOWS;
ALTER SERVER ROLE sysadmin ADD MEMBER [DOMAIN\svc-sqlsync];
```

#### On the Central Database Server

```sql
USE SqlSyncDb;
CREATE USER [DOMAIN\svc-sqlsync] FOR LOGIN [DOMAIN\svc-sqlsync];
ALTER ROLE db_owner ADD MEMBER [DOMAIN\svc-sqlsync];
```

### Connection String Security

Always use encrypted connections in production:

```json
"CentralDb": "Server=CENTRAL-SQL;Database=SqlSyncDb;Integrated Security=True;Encrypt=True;TrustServerCertificate=False;"
```

> **Warning:** SqlSync transfers login password hashes between instances. While these are hashed and not plaintext, they must still be protected in transit. Always use `Encrypt=True` and a valid, trusted TLS certificate on all SQL Server instances involved in synchronization.

### Web Portal Access

- SqlSync uses built-in user accounts and, optionally, Active Directory users and groups (see [Section 9](#9-authentication--user-management))
- Change the default `admin` password immediately after deployment
- Restrict access using the two-role model: `SysAdmin` for full control, `User` for scoped Sync Group access
- Do not register very large AD groups such as Domain Users, especially as SysAdmin
- Do not expose the SqlSync web portal to untrusted networks

### Password Hash Handling

SqlSync reads hashed passwords from `sys.sql_logins` on the primary using `LOGINPROPERTY(name, 'PasswordHash')`. These binary hashes are used with `CREATE LOGIN ... WITH PASSWORD = <hash> HASHED`. No plaintext passwords are stored, logged, or transmitted in readable form.

### Linked Server Security Limitations

SQL Server does not expose linked server remote login passwords through any system view or DMV. As a result, SqlSync gives each linked server it creates a **self-mapping** login only, so connections use the caller's own credentials. Password-based login mappings must be added manually on each secondary with `sp_addlinkedsrvlogin`.

These manual mappings are kept as long as the connection definition (provider, data source, catalog, provider string or location) is the same on both servers. If the definition changes on the primary, SqlSync must **drop and re-create** the linked server on the secondary, and its manual mappings are lost. Add them again after such a change. The sync history shows it as "login mappings reset to self-mapping".

## 11. Sync Technical Reference

### Login Sync

SqlSync reads all SQL and Windows logins from the primary via `sys.server_principals` and `sys.sql_logins`. For each login:

- **SID is preserved:** The login is created on the secondary with `SID = <original SID>`. This prevents orphaned database users after failover, since database users are mapped to logins by SID.
- **Hashed passwords:** SQL logins are created using `CREATE LOGIN ... WITH PASSWORD = <hash> HASHED, SID = <sid>`.
- **Windows logins:** Created with `CREATE LOGIN [DOMAIN\User] FROM WINDOWS`.
- **Existing logins:** If the login already exists but with a different password hash or properties, it is updated using `ALTER LOGIN`. This covers the password, password policy, default database and enabled state.
- **Different SID:** If a SQL login exists on the secondary with a different SID, SqlSync reports it as **Failed** in every run and does not change the SID. Fixing it means dropping the login, so a DBA must do it. See [Section 13](#13-troubleshooting).

**Automatically excluded logins (regardless of ExcludeLoginList):**

- `sa`
- Logins beginning with `NT AUTHORITY\`
- Logins beginning with `NT SERVICE\`
- Logins beginning with `##` (internal system logins)

### Server Role Sync

User-defined server roles are synchronized by:

1. Creating any roles that exist on primary but not on secondary
2. Querying role membership on primary and ensuring the same members exist on secondary

Built-in server roles (`sysadmin`, `dbcreator`, etc.) are not created, but their membership is synchronized. Logins in `ExcludeLoginList` are never added to a role. SqlSync does not remove members from roles on the secondary.

**Direct permissions:** SqlSync also copies server permissions that were granted or denied directly to a login or a user-defined server role, such as VIEW SERVER STATE. This includes permissions on another login, a server role or an endpoint. If the primary and secondary disagree, for example GRANT on one and DENY on the other, the secondary is changed to match the primary. Permissions that only the secondary has are kept.

**Not copied:** Permissions of public, sa, the automatically excluded logins and the logins in ExcludeLoginList. If the login, role or endpoint does not exist on the secondary, the permission is reported as Skipped. If the primary denies a permission that the secondary has WITH GRANT OPTION, it is reported as Failed. Revoke it on the secondary with CASCADE, then sync again.

### Custom Messages, Database Mail and Proxies

Alerts and jobs depend on these objects, so SqlSync copies them as one group before the alerts and jobs. The group has one switch and one transaction: either everything in it is copied, or nothing is. If one object fails, the sync history names it, and the group is tried again on the next run.

- **Custom messages:** Messages above 50000, in every language, with their severity and event log setting. Existing messages are changed to match the primary.
- **Database Mail:** Missing accounts and profiles are added. Existing ones are not changed, because sender names often differ between servers. The default profile of the secondary is kept.
- **Proxies:** Missing SQL Agent proxies are added, with the credential they use. Existing ones are not changed.
- **Passwords:** SQL Server does not expose them, so they are not copied. Enter each one on the secondary where the sync history says PASSWORD NEEDED.

### Operator and Alert Sync

SQL Agent Operators and Alerts are read from `msdb.dbo.sysoperators` and `msdb.dbo.sysalerts` on the primary and recreated on each secondary using `sp_add_operator` and `sp_add_alert`. Existing objects with the same name are updated using `sp_update_operator` / `sp_update_alert`.

Performance and WMI alerts contain the instance name, which is changed to the name of the secondary instance. If an alert starts a job that is not on the secondary yet, the link is added by the next sync. WMI alerts can be created only while SQL Server Agent is running on the secondary.

### Job Sync

SQL Agent Jobs are read from `msdb.dbo.sysjobs` on the primary. For each job:

- The job is created on the secondary with its steps, schedules, start step, notifications, step database user and step proxy
- If the definition differs from the primary, the job is dropped and recreated in one transaction. If that fails, the existing job stays as it was
- The job is created with **`@enabled = 0`** **(disabled)** to prevent it from running on the secondary while it is not the primary
- If a job with the same name is enabled on the secondary, it is **disabled**. To let a job run on both servers, such as a local backup job, add it to `ExcludeJobList`
- After a failover, the DBA must enable jobs on the new primary. See [Section 7](#7-always-on-failover-handling)
- `syspolicy_purge_history` is never synchronized, because SQL Server creates its own copy on every instance
- **Missing proxy:** If a step uses a SQL Agent proxy that does not exist on the secondary, the job is reported as **Failed** and not changed. Create the proxy there first
- **Missing operator:** Notifications to an operator that does not exist on the secondary are switched off in the secondary's copy
- **Owner fallback:** If the job owner login does not exist on the secondary, the job owner is set to `sa`. This is why Login sync must run before Job sync.

### Linked Server Sync

When `SyncLinkedServers` is enabled, SqlSync reads linked server definitions from `sys.servers` on the primary (filtering to `is_linked = 1`). For each linked server:

- The definition and server options are read from both servers and compared
- If they are the same, nothing is changed on the secondary
- If only server options differ (such as RPC or timeouts), they are changed in place with `sp_serveroption`, and login mappings are kept
- If the connection definition differs (provider, data source, catalog, provider string or location), the linked server is **dropped** and **re-created** using `sp_addlinkedserver`
- A new or re-created linked server gets a self-mapping login using `sp_addlinkedsrvlogin`
- **Password-based login mappings are not synced** because SQL Server does not expose remote login passwords through any system view

> **Warning:** When a linked server is re-created, any manual login mappings on the secondary are lost. Add them again afterwards.

### Sync Order

The sync pipeline always runs in this fixed order to respect dependencies:

```text
1. Logins          (must exist before jobs can reference them as owners)
2. Server Roles    (roles, their members, then direct permissions)
3. Messages, Mail, Proxies  (needed by alerts and jobs; all or none)
4. Operators       (referenced by alerts)
5. Alerts          (reference operators and messages)
6. SQL Agent Jobs  (reference logins as owners, and proxies)
7. Linked Servers  (independent; runs last)
```

## 12. Windows Service Reference

### Service Identity

| Property | Value |
|---|---|
| Service Name | `SqlSyncWorker` |
| Display Name | `SqlSync Synchronization Service` |
| Startup Type | Automatic |
| Log On As | Domain service account |

### Service Management Commands

```bat
# Install
sc create "SqlSyncWorker" binPath= "C:\Services\SqlSync.WorkerService\SqlSync.WorkerService.exe" start= auto DisplayName= "SqlSync Synchronization Service"

# Start
sc start "SqlSyncWorker"
# or
net start SqlSyncWorker

# Stop
sc stop "SqlSyncWorker"
# or
net stop SqlSyncWorker

# Uninstall (stop first)
sc stop "SqlSyncWorker"
sc delete "SqlSyncWorker"
```

### Log Location

The Worker Service writes logs to the places below. It does not write log files.

- **Windows Event Log:** Application log, Source: `SqlSync.WorkerService`
- **Console output:** When run interactively for testing (`dotnet run`)

To view event log entries:

```bat
eventvwr.msc
# Navigate to: Windows Logs > Application > Filter by Source: SqlSync.WorkerService
```

### Scheduler Behavior

The Worker Service runs a background loop that:

1. Wakes up every 60 seconds
2. Queries `SyncGroups` for groups where the next scheduled sync time has passed
3. Initiates the sync pipeline for each due group, but only for servers in an availability group
4. Updates `SyncHistory` with results
5. Checks AG role states for all registered instances
6. Returns to sleep

The AG role check interval is configured separately from the sync interval:

```json
"AgRoleCheck": {
  "IntervalMinutes": 5
}
```

## 13. Troubleshooting

### "Sync skipped — possible failover"

**Cause:** A failover has occurred. The instance configured as Primary in the sync group is now a Secondary.

**Resolution:** Follow the post-failover steps in [Section 7](#7-always-on-failover-handling). Update instance roles and the sync group's Primary Instance assignment.

### Email Not Sending

**Symptoms:** No emails received; Email Report History shows failures or is empty.

**Checklist:**

1. Verify the `MailProfileName` in SqlSync exactly matches the name in `msdb.dbo.sysmail_profile`
2. Confirm Database Mail is enabled: `EXEC sp_configure 'show advanced options', 1; RECONFIGURE; EXEC sp_configure 'Database Mail XPs';`
3. Click **Test DB Mail** in the Reports page
4. Check `msdb.dbo.sysmail_event_log` for error messages
5. Verify the SQL Agent account has access to the mail profile

### Login Sync Fails: "SID differs for login"

**Cause:** The login was manually created on the secondary with a different SID than the primary.

**Resolution:**

1. On the secondary, note any server permissions that were granted directly to the login. The next sync copies back only the ones the primary also has
2. Drop the conflicting login from the secondary: `DROP LOGIN [LoginName];`
3. Re-run the sync — SqlSync will recreate it with the correct SID from the primary
4. Grant any noted permissions that are still missing, and reassign any users in databases outside the AG that were mapped to the old login

### Job Sync Fails: Owner Login Not Found

**Cause:** The job on the primary has an owner login that does not yet exist on the secondary.

**Resolution:** Ensure Login sync is enabled and runs successfully before Job sync. The sync pipeline enforces this order, but if a Login sync failed earlier in the run, job creation may fail. Check sync history detail for Login errors and resolve those first.

### Connection Test Fails

**Symptoms:** "Test Connection" button returns an error on the Instances page.

**Checklist:**

- Named instances require SQL Browser service to be running on the target server
- Use format `SERVER\INSTANCE` for named instances; `SERVER` or `SERVER,1433` for default instances
- Check firewall rules: TCP port 1433 (default) or the named instance's dynamic port must be open
- Verify the SqlSync service account can authenticate to the target SQL Server
- Confirm the target SQL Server is running and accepting connections

### Login Page: "Invalid username or password"

**Cause:** Incorrect credentials entered, or the user account does not exist.

**Resolution:**

1. Verify the username and password. Credentials are case-sensitive.
2. If this is a fresh deployment, use the default admin credentials: `admin` / the `DefaultAdmin:Password` value you set
3. If the password was changed and forgotten, another SysAdmin can reset it via User Management. If no SysAdmin can log in, a DBA can rename the existing `admin` user in the `AppUsers` table, set `DefaultAdmin:Password` in the web app’s settings file and restart the web app, which then creates a new `admin` account with that password. Change that password immediately. Re-running `02_CreateAuthTables.sql` does not reset passwords.

### Login Page: "Your Windows account is not yet registered in SqlSync"

**Cause:** Neither the Windows account nor any AD group it belongs to is registered under **User Management**, or the record is inactive.

**Resolution:**

1. Register the account or one of its AD groups, or ask an AD administrator to add it to a registered group. Until then, sign in with a username and password
2. After a change in AD, sign out of Windows and in again, then open SqlSync again

### Access Denied Page Appears

**Cause:** The logged-in user does not have the required role to access the requested page.

**Resolution:**

- **Instances** and **Mismatch Log** pages require the `SysAdmin` role
- **User Management** pages require the `SysAdmin` role
- Sync Groups are filtered by assignment — if a `User` sees no groups, a SysAdmin must assign groups via **User Management > Edit**

### Linked Server Sync: Login Mappings Missing After Sync

**Cause:** The linked server is new on the secondary, or its connection definition changed and SqlSync re-created it. Password-based login mappings cannot be transferred because SQL Server does not expose remote login passwords.

**Resolution:**

1. Add the required password-based login mappings on the secondary using `sp_addlinkedsrvlogin`. Later syncs keep them unless the connection definition changes again
2. Alternatively, turn off `SyncLinkedServers` for the group and manage its linked servers manually

### Build Error: NU1605 Package Downgrade

**Error message:** `NU1605: Detected package downgrade: Microsoft.Extensions.Hosting.WindowsServices`

**Resolution:**

```bat
cd SqlSync.WorkerService
dotnet add package Microsoft.Extensions.Hosting.WindowsServices --version 10.0.16
dotnet restore
dotnet build
```

## 14. appsettings.json Reference

Both programs also read an optional `appsettings.Local.json` in the same folder, and its values override `appsettings.json`. Keep real server names and passwords there: it is not committed to Git or included in published builds.

### SqlSync.Web — appsettings.json

```json
{
  "ConnectionStrings": {
    "CentralDb": "Server=CENTRAL-SQL;Database=SqlSyncDb;Integrated Security=True;Encrypt=True;"
  },
  "DefaultAdmin": {
    "Password": "CHOOSE_A_STRONG_PASSWORD"
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.AspNetCore": "Warning"
    }
  },
  "AllowedHosts": "*"
}
```

| Key | Description |
|---|---|
| `ConnectionStrings:CentralDb` | Connection string to the central `SqlSyncDb` database |
| `DefaultAdmin:Password` | First password for the `admin` account. Only used when no `admin` account exists |
| `Logging:LogLevel:Default` | Minimum log level for application logging |
| `AllowedHosts` | Kestrel host filtering; use `*` or restrict to specific hostnames |

### SqlSync.WorkerService — appsettings.json

```json
{
  "ConnectionStrings": {
    "CentralDb": "Server=CENTRAL-SQL;Database=SqlSyncDb;Integrated Security=True;Encrypt=True;"
  },
  "AgRoleCheck": {
    "IntervalMinutes": 5
  },
  "Logging": {
    "LogLevel": {
      "Default": "Information",
      "Microsoft.Hosting.Lifetime": "Information"
    },
    "EventLog": {
      "LogLevel": {
        "Default": "Information"
      }
    }
  }
}
```

| Key | Description |
|---|---|
| `ConnectionStrings:CentralDb` | Must match the Web project — points to the same central database |
| `AgRoleCheck:IntervalMinutes` | How often (in minutes) the Worker Service checks live AG roles for all instances |
| `Logging:EventLog` | Configures Windows Event Log output; visible in Event Viewer under Application log |

## 15. Glossary

| Term | Definition |
|---|---|
| **AG** | Always On Availability Group — a SQL Server high availability feature that provides automatic failover for a set of user databases |
| **Primary Replica** | The AG node that currently accepts read/write connections and is the source of data for synchronization in SqlSync |
| **Secondary Replica** | An AG node that receives replicated database data but does not accept write connections; the target for SqlSync's instance-level object synchronization |
| **Instance-level Object** | A SQL Server object that exists at the server (instance) level, not within a specific database — includes logins, server roles, SQL Agent jobs, operators, and alerts. These are NOT replicated by Always On AGs |
| **SID** | Security Identifier — a unique binary value assigned to each SQL Server login. Matching SIDs between the primary and secondary logins prevents orphaned database users after failover |
| **Sync Group** | A SqlSync configuration record that links one primary instance to one or more secondary instances and defines what to sync and how often |
| **Sync Module** | One of the components within the SqlSync sync engine, each responsible for a specific object type: Logins, Server Roles (with permissions), Custom Messages with Database Mail and Proxies, Operators, Alerts, Jobs, and Linked Servers |
| **Role Mismatch** | A condition where the `Role` stored in SqlSync's `SqlInstances` table (`Primary`/`Secondary`) does not match the live role reported by `sys.dm_hadr_availability_replica_states` on that instance — typically caused by an AG failover |
| **Database Mail** | A SQL Server feature (`sp_send_dbmail`) that enables sending email from within SQL Server using an SMTP server, required by SqlSync for all email reporting and alerting features |
| **Orphaned User** | A database user whose SID does not match any server login — this commonly occurs after failover if login SIDs are not preserved, causing application authentication failures |
| **Fix Role** | A one-click action in the SqlSync Instances page that queries the live AG state for an instance and updates the stored Role to match, resolving a role mismatch without manual editing |
| **ExcludeLoginList** | A JSON array in the Sync Configuration that lists login names to skip during login synchronization |
| **hashed password** | The binary hash of a SQL login's password, read from `sys.sql_logins` and used with `CREATE LOGIN ... WITH PASSWORD = <hash> HASHED` to replicate credentials without exposing plaintext passwords |

## 16. Servers Without Always On and Migration

SqlSync does not need Always On or a Windows failover cluster. It connects to each server separately and copies server-level objects from the source server to the target server. The Always On requirement in [Section 2](#2-system-requirements) applies only to servers that are in an availability group.

You can use SqlSync this way to:

- Update a standby server when you choose
- Migrate server-level objects to a new server or a newer SQL Server version, for example from SQL Server 2016 to SQL Server 2022

### What Is Different Without Always On

- **Manual sync only:** The Worker Service never syncs servers that are not in an availability group, even if their group is active. They are synced only when you click **Sync Now**.
- **Direction:** Set the **Role** of the source instance to `Primary` and the target to `Secondary`. SqlSync relies on these settings alone, because there is no live AG role to check.
- **Databases:** SqlSync does not copy databases. Use backup and restore, log shipping or replication.
- **No failover detection:** There are no role mismatch alerts. If you switch servers, change the roles and the primary instance of the group yourself before you click **Sync Now** again. Otherwise the sync can overwrite changes on the new server.
- **Jobs:** SQL Agent jobs are created disabled on the target, the same as on an AG secondary.
- **Windows logins:** They work only if the target server is in the same domain or a trusted domain.

### Migrate to a New Server

The old server is the source, and SqlSync only reads from it. All changes are made on the new server. Try the migration on a test server first.

1. Restore the databases on the new server. A login cannot be created if its default database is missing there.
2. Check that the Windows accounts of the SQL Agent proxies can be used on the new server. If one cannot, for example a local account of the old server, create that proxy on the new server first. Otherwise its whole group is reported as **Failed**.
3. Under **Instances**, add the old server as `Primary` and the new server as `Secondary`. Then create a sync group for them. It will not sync until you click **Sync Now**.
4. Click **Validate**, choose **Objects SqlSync can sync**, and review the differences. Then choose **Objects SqlSync does not sync** to see what you must move yourself. Nothing is changed.
5. Click **Sync Now**, then open the run in **Sync History**. Fix anything marked **Failed** and sync again. You can repeat this as often as you need.
6. On the day you switch over, run a final sync. Do not sync this group again afterwards, because that would disable the jobs on the new server and overwrite changes made there.
7. Enable the jobs on the new server with the script below, then disable them on the old server so that they do not run on both.
8. When the migration is finished, delete the group.

Run this query on the **old** server before you disable its jobs. It lists a command for each enabled job. Run those commands on the **new** server:

```sql
SELECT 'EXEC msdb.dbo.sp_update_job @job_name = N''' + REPLACE(name, '''', '''''')
     + ''', @enabled = 1;'
FROM msdb.dbo.sysjobs
WHERE enabled = 1;
```

### What You Must Move Yourself

SqlSync does not copy these items:

- Databases and their data
- Linked server passwords. Also test every linked server that uses the `SQLNCLI` provider. SQL Server 2022 no longer includes it, so you may need to use `MSOLEDBSQL` instead
- Passwords of Database Mail accounts and SQL Agent proxies. The sync history marks each one PASSWORD NEEDED. Other credentials are not copied
- Server settings (`sp_configure`), server triggers and certificates, including the certificates for encrypted (TDE) databases. **Validate** > **Objects SqlSync does not sync** shows the differences
- Permissions granted to the `public` role (also shown there)
- SSIS packages, and files or folders that the jobs use

---

*SqlSync User Manual — Generated 2026-03-14*

*For issues or enhancements, contact your database administration team.*
