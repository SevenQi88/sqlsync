# SqlSync

SqlSync keeps SQL Server instance-level objects the same across the nodes of an Always On Availability Group. It copies them from a primary instance to one or more secondaries:

- Logins, including password hashes
- Server role memberships, and server permissions given directly to logins and roles
- SQL Agent jobs, operators and alerts
- Custom messages, Database Mail and SQL Agent proxies, copied together or not at all (without passwords)
- Linked servers

SQL Agent jobs are always kept disabled on secondaries, so a job never runs on two servers at once. After a failover, you enable the jobs you need on the new primary. See [Always On Failover Handling](SqlSync-User-Manual.md#7-always-on-failover-handling) before you change the sync direction.

It also detects when an instance's configured role no longer matches its actual role in the Availability Group, and emails the people you choose.

People sign in to the website with a username and password, or automatically with a Windows account that is registered, or belongs to a registered Active Directory group. See [Active Directory sign-in](SqlSync/OPERATORS_GUIDE.md#active-directory-sign-in).

## Components

| Project | Purpose |
|---|---|
| `SqlSync.Web` | Management website (ASP.NET Core MVC, hosted in IIS) |
| `SqlSync.WorkerService` | Windows Service that runs scheduled syncs, role checks and daily emails |
| `SqlSync.Core`, `SqlSync.Data`, `SqlSync.SyncEngine` | Shared libraries |

Both programs use one central SQL Server database, `SqlSyncDb`.

## Requirements

- .NET 10 SDK or later to build, and the .NET 10 Hosting Bundle on servers
- A central SQL Server instance, with Database Mail set up if you want email
- A SQL login with enough permission on every managed instance (usually `sysadmin`)

## Setup

1. Run the scripts in `SqlSync/db` on the central SQL Server, in number order.

2. Create `SqlSync/src/SqlSync.Web/appsettings.Local.json`:

   ```json
   {
     "ConnectionStrings": {
       "CentralDb": "Server=YOUR_CENTRAL_SQL_SERVER;Database=SqlSyncDb;User Id=YOUR_LOGIN;Password=YOUR_PASSWORD;TrustServerCertificate=True;"
     },
     "DefaultAdmin": {
       "Password": "CHOOSE_A_STRONG_PASSWORD"
     }
   }
   ```

3. Create the same file in `SqlSync/src/SqlSync.WorkerService`, without the `DefaultAdmin` section.

4. Build and start the website:

   ```bash
   cd SqlSync
   dotnet build SqlSync.sln
   dotnet run --project src/SqlSync.Web
   ```

5. Sign in as `admin` with the password you chose, then change it. To sign in with your Windows account instead, add it under **User Management** > **Add AD User or Group**.

Git ignores `appsettings.Local.json`. Never put real server names or passwords in `appsettings.json`.

The worker starts syncing scheduled groups as soon as it runs, so point it at a test environment first.

## Documentation

- [Full user manual](SqlSync-User-Manual.md): installation, every page and setting, security and troubleshooting
- [Operator's guide](SqlSync/OPERATORS_GUIDE.md): shorter guide to daily use and updates
- [Architecture](SqlSync/ARCHITECTURE.md): design, database tables and configuration

## License

SqlSync is released under the [MIT License](LICENSE).
