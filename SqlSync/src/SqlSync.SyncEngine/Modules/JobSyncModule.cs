using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.DTOs;
using SqlSync.Core.Helpers;
using SqlSync.Core.Interfaces;
using SqlSync.Core.Models;

namespace SqlSync.SyncEngine.Modules;

public class JobSyncModule : ISyncModule
{
    private readonly ILogger<JobSyncModule> _logger;
    public string ModuleName => "Jobs";

    public JobSyncModule(ILogger<JobSyncModule> logger) => _logger = logger;

    public async Task<SyncModuleResult> ExecuteAsync(SqlInstance primary, SqlInstance secondary, SyncConfiguration config)
    {
        var result = new SyncModuleResult { ModuleName = ModuleName };
        try
        {
            using var primConn = new SqlConnection(primary.ConnectionString);
            using var secConn = new SqlConnection(secondary.ConnectionString);

            var excludes = ExcludeList.ParseJobs(config.ExcludeJobList);
            var primaryJobs = await GetJobsAsync(primConn);
            var secondaryJobs = (await GetJobsAsync(secConn))
                .GroupBy(j => j.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var secondaryLogins = (await secConn.QueryAsync<string>("SELECT name FROM sys.server_principals"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var secondaryOperators = (await secConn.QueryAsync<string>("SELECT name FROM msdb.dbo.sysoperators"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var secondaryProxies = (await secConn.QueryAsync<string>("SELECT name FROM msdb.dbo.sysproxies"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var job in primaryJobs)
            {
                if (excludes.Contains(job.Name)) { result.ObjectsSkipped++; continue; }

                try
                {
                    // Without its proxy a step would run as the SQL Agent service account, so stop before changing anything.
                    var missingProxy = job.Steps.Select(st => st.ProxyName)
                        .FirstOrDefault(p => !string.IsNullOrEmpty(p) && !secondaryProxies.Contains(p));
                    if (missingProxy != null)
                        throw new InvalidOperationException($"SQL Agent proxy '{missingProxy}' does not exist on the secondary. Create it there, then sync again.");

                    AdaptToSecondary(job, secondaryLogins, secondaryOperators);

                    if (secondaryJobs.TryGetValue(job.Name, out var secJob))
                    {
                        var differences = CompareJobs(job, secJob);

                        if (differences.Count > 0)
                        {
                            // Different — drop and recreate so the definition matches the primary.
                            await ReplaceJobAsync(secConn, job, dropExisting: true);
                            result.ObjectsUpdated++;
                            result.Log("Updated", job.Name, $"Updated job: {job.Name} ({string.Join("; ", differences)})");
                        }
                        else if (secJob.Enabled)
                        {
                            // Same definition — switch it off in place, which keeps its run history.
                            await secConn.ExecuteAsync("EXEC msdb.dbo.sp_update_job @job_name = @Name, @enabled = 0", new { job.Name });
                            result.ObjectsUpdated++;
                        }
                        else
                        {
                            // Identical — leave the secondary's job (and its history) untouched.
                            result.ObjectsUnchanged++;
                        }

                        // Always recorded, so a DBA can see which jobs were running here before a role change.
                        if (secJob.Enabled)
                            result.Log("Updated", job.Name, $"Disabled job on secondary: {job.Name}");
                    }
                    else
                    {
                        await ReplaceJobAsync(secConn, job, dropExisting: false);
                        result.ObjectsCreated++;
                        result.Log("Created", job.Name, $"Created job (disabled): {job.Name}");
                    }
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Log("Failed", job.Name, $"Failed job [{job.Name}]: {ex.Message}");
                    _logger.LogError(ex, "Failed to sync job {Job}", job.Name);
                }
            }
            result.Success = true;
        }
        catch (Exception ex)
        {
            result.Success = false;
            result.ErrorMessage = ex.Message;
            _logger.LogError(ex, "JobSyncModule failed");
        }
        return result;
    }

    // Changes the primary's definition to what the secondary can hold: a missing owner becomes sa, and
    // notifications to an operator that doesn't exist there are switched off.
    private static void AdaptToSecondary(JobInfo job, HashSet<string> logins, HashSet<string> operators)
    {
        if (!logins.Contains(job.OwnerLoginName)) job.OwnerLoginName = "sa";

        bool Missing(string? op) => string.IsNullOrEmpty(op) || !operators.Contains(op);
        if (Missing(job.EmailOperator)) { job.EmailOperator = null; job.NotifyLevelEmail = 0; }
        if (Missing(job.NetsendOperator)) { job.NetsendOperator = null; job.NotifyLevelNetsend = 0; }
        if (Missing(job.PageOperator)) { job.PageOperator = null; job.NotifyLevelPage = 0; }
    }

    // Returns a short description of every difference; an empty list means the definitions are identical.
    // The enabled state is not compared: jobs are always disabled on a secondary.
    private static List<string> CompareJobs(JobInfo prim, JobInfo sec)
    {
        var diffs = new List<string>();

        if (!SameText(prim.Description, sec.Description)) diffs.Add("description");
        if (!string.Equals(prim.OwnerLoginName, sec.OwnerLoginName, StringComparison.OrdinalIgnoreCase)) diffs.Add("owner");
        if (!string.Equals(prim.CategoryName, sec.CategoryName, StringComparison.OrdinalIgnoreCase)) diffs.Add("category");
        if (prim.StartStepId != sec.StartStepId) diffs.Add("start step");
        if (prim.DeleteLevel != sec.DeleteLevel) diffs.Add("automatic delete");
        if (prim.NotifyLevelEventlog != sec.NotifyLevelEventlog) diffs.Add("event log notification");
        if (prim.NotifyLevelEmail != sec.NotifyLevelEmail || !SameName(prim.EmailOperator, sec.EmailOperator)) diffs.Add("email notification");
        if (prim.NotifyLevelNetsend != sec.NotifyLevelNetsend || !SameName(prim.NetsendOperator, sec.NetsendOperator)) diffs.Add("net send notification");
        if (prim.NotifyLevelPage != sec.NotifyLevelPage || !SameName(prim.PageOperator, sec.PageOperator)) diffs.Add("pager notification");

        // Steps — compared in step order
        var pSteps = prim.Steps.OrderBy(s => s.StepId).ToList();
        var sSteps = sec.Steps.OrderBy(s => s.StepId).ToList();
        if (pSteps.Count != sSteps.Count)
        {
            diffs.Add($"step count {sSteps.Count} → {pSteps.Count}");
        }
        else
        {
            for (int i = 0; i < pSteps.Count; i++)
            {
                if (!SameStep(pSteps[i], sSteps[i]))
                    diffs.Add($"step {pSteps[i].StepId} '{pSteps[i].StepName}'");
            }
        }

        // Schedules — compared as a set (order doesn't matter)
        var pSched = prim.Schedules.Select(ScheduleKey).OrderBy(k => k, StringComparer.Ordinal).ToList();
        var sSched = sec.Schedules.Select(ScheduleKey).OrderBy(k => k, StringComparer.Ordinal).ToList();
        if (!pSched.SequenceEqual(sSched, StringComparer.Ordinal)) diffs.Add("schedules");

        return diffs;
    }

    private static bool SameStep(JobStepInfo p, JobStepInfo s)
    {
        return p.StepId == s.StepId
            && string.Equals(p.StepName, s.StepName, StringComparison.Ordinal)
            && string.Equals(p.SubSystem, s.SubSystem, StringComparison.OrdinalIgnoreCase)
            && string.Equals(p.Command ?? "", s.Command ?? "", StringComparison.Ordinal)
            // SQL Agent may fill in a default database when the primary's step has none, so only
            // compare the database when the primary actually specifies one.
            && (string.IsNullOrEmpty(p.DatabaseName) || string.Equals(p.DatabaseName, s.DatabaseName, StringComparison.OrdinalIgnoreCase))
            && SameText(p.DatabaseUserName, s.DatabaseUserName)
            && SameName(p.ProxyName, s.ProxyName)
            && p.CmdExecSuccessCode == s.CmdExecSuccessCode
            && p.OnSuccessAction == s.OnSuccessAction
            && p.OnFailAction == s.OnFailAction
            && p.OnSuccessStepId == s.OnSuccessStepId
            && p.OnFailStepId == s.OnFailStepId
            && p.RetryAttempts == s.RetryAttempts
            && p.RetryInterval == s.RetryInterval
            && SameText(p.OutputFileName, s.OutputFileName)
            && p.Flags == s.Flags;
    }

    private static string ScheduleKey(JobScheduleInfo s) =>
        string.Join("|", s.ScheduleName, s.Enabled, s.FreqType, s.FreqInterval, s.FreqSubdayType,
            s.FreqSubdayInterval, s.FreqRelativeInterval, s.FreqRecurrenceFactor,
            s.ActiveStartDate, s.ActiveEndDate, s.ActiveStartTimeOfDay, s.ActiveEndTimeOfDay);

    // Treats null and empty as equal.
    private static bool SameText(string? a, string? b) =>
        string.Equals(a ?? "", b ?? "", StringComparison.Ordinal);

    private static bool SameName(string? a, string? b) =>
        string.Equals(a ?? "", b ?? "", StringComparison.OrdinalIgnoreCase);

    private async Task<List<JobInfo>> GetJobsAsync(SqlConnection conn)
    {
        const string jobSql = @"
            SELECT j.job_id AS JobId, j.name AS Name, j.description AS Description,
                   j.enabled AS Enabled, j.start_step_id AS StartStepId,
                   j.delete_level AS DeleteLevel, j.notify_level_eventlog AS NotifyLevelEventlog,
                   j.notify_level_email AS NotifyLevelEmail, j.notify_level_netsend AS NotifyLevelNetsend,
                   j.notify_level_page AS NotifyLevelPage,
                   oe.name AS EmailOperator, ons.name AS NetsendOperator, op.name AS PageOperator,
                   COALESCE(l.name, 'sa') AS OwnerLoginName, c.name AS CategoryName
            FROM msdb.dbo.sysjobs j
            LEFT JOIN sys.server_principals l ON j.owner_sid = l.sid
            JOIN msdb.dbo.syscategories c ON j.category_id = c.category_id
            LEFT JOIN msdb.dbo.sysoperators oe  ON j.notify_email_operator_id = oe.id
            LEFT JOIN msdb.dbo.sysoperators ons ON j.notify_netsend_operator_id = ons.id
            LEFT JOIN msdb.dbo.sysoperators op  ON j.notify_page_operator_id = op.id
            ORDER BY j.name";

        const string stepSql = @"
            SELECT st.step_id AS StepId, st.step_name AS StepName, st.subsystem AS SubSystem,
                   st.database_user_name AS DatabaseUserName, p.name AS ProxyName,
                   st.cmdexec_success_code AS CmdExecSuccessCode,
                   command AS Command, database_name AS DatabaseName,
                   on_success_action AS OnSuccessAction, on_fail_action AS OnFailAction,
                   on_success_step_id AS OnSuccessStepId, on_fail_step_id AS OnFailStepId,
                   retry_attempts AS RetryAttempts, retry_interval AS RetryInterval,
                   output_file_name AS OutputFileName, flags AS Flags
            FROM msdb.dbo.sysjobsteps st
            LEFT JOIN msdb.dbo.sysproxies p ON st.proxy_id = p.proxy_id
            WHERE st.job_id = @JobId ORDER BY st.step_id";

        const string scheduleSql = @"
            SELECT s.name AS ScheduleName, s.enabled AS Enabled,
                   s.freq_type AS FreqType, s.freq_interval AS FreqInterval,
                   s.freq_subday_type AS FreqSubdayType, s.freq_subday_interval AS FreqSubdayInterval,
                   s.freq_relative_interval AS FreqRelativeInterval,
                   s.freq_recurrence_factor AS FreqRecurrenceFactor,
                   s.active_start_date AS ActiveStartDate, s.active_end_date AS ActiveEndDate,
                   s.active_start_time AS ActiveStartTimeOfDay, s.active_end_time AS ActiveEndTimeOfDay
            FROM msdb.dbo.sysjobschedules js
            JOIN msdb.dbo.sysschedules s ON js.schedule_id = s.schedule_id
            WHERE js.job_id = @JobId";

        var jobs = (await conn.QueryAsync<JobInfo>(jobSql)).ToList();
        foreach (var job in jobs)
        {
            job.Steps = (await conn.QueryAsync<JobStepInfo>(stepSql, new { JobId = job.JobId })).ToList();
            job.Schedules = (await conn.QueryAsync<JobScheduleInfo>(scheduleSql, new { JobId = job.JobId })).ToList();
        }
        return jobs;
    }

    // Runs in one transaction, so a failure leaves the secondary's existing job exactly as it was.
    private static async Task ReplaceJobAsync(SqlConnection conn, JobInfo job, bool dropExisting)
    {
        if (conn.State != System.Data.ConnectionState.Open) await conn.OpenAsync();
        using var tx = conn.BeginTransaction();
        try
        {
            if (dropExisting)
                await conn.ExecuteAsync(
                    "EXEC msdb.dbo.sp_delete_job @job_name = @Name, @delete_unused_schedule = 1",
                    new { job.Name }, tx);
            await CreateJobAsync(conn, tx, job);
            tx.Commit();
        }
        catch
        {
            // Some msdb procedures roll back themselves, in which case there is nothing left to undo.
            try { tx.Rollback(); } catch (Exception ex) when (ex is InvalidOperationException or SqlException) { }
            throw;
        }
    }

    private static async Task CreateJobAsync(SqlConnection conn, SqlTransaction tx, JobInfo job)
    {
        // Ensure category exists
        await conn.ExecuteAsync(@"
            IF NOT EXISTS (SELECT 1 FROM msdb.dbo.syscategories WHERE name = @Name AND category_class = 1)
                EXEC msdb.dbo.sp_add_category @class = N'JOB', @type = N'LOCAL', @name = @Name",
            new { Name = job.CategoryName }, tx);

        // Add job — always disabled, so it can't run on two servers at once. A DBA enables it after a failover.
        await conn.ExecuteAsync(@"
            EXEC msdb.dbo.sp_add_job
                @job_name = @Name,
                @description = @Description,
                @enabled = 0,
                @owner_login_name = @OwnerLogin,
                @category_name = @CategoryName,
                @delete_level = @DeleteLevel,
                @notify_level_eventlog = @NotifyLevelEventlog,
                @notify_level_email = @NotifyLevelEmail,
                @notify_level_netsend = @NotifyLevelNetsend,
                @notify_level_page = @NotifyLevelPage,
                @notify_email_operator_name = @EmailOperator,
                @notify_netsend_operator_name = @NetsendOperator,
                @notify_page_operator_name = @PageOperator",
            new { job.Name, Description = job.Description ?? "", OwnerLogin = job.OwnerLoginName, job.CategoryName,
                  job.DeleteLevel, job.NotifyLevelEventlog, job.NotifyLevelEmail, job.NotifyLevelNetsend, job.NotifyLevelPage,
                  job.EmailOperator, job.NetsendOperator, job.PageOperator }, tx);

        // Add steps
        foreach (var step in job.Steps.OrderBy(s => s.StepId))
        {
            await conn.ExecuteAsync(@"
                EXEC msdb.dbo.sp_add_jobstep
                    @job_name = @JobName,
                    @step_id = @StepId,
                    @step_name = @StepName,
                    @subsystem = @SubSystem,
                    @command = @Command,
                    @database_name = @DatabaseName,
                    @database_user_name = @DatabaseUserName,
                    @proxy_name = @ProxyName,
                    @cmdexec_success_code = @CmdExecSuccessCode,
                    @on_success_action = @OnSuccessAction,
                    @on_success_step_id = @OnSuccessStepId,
                    @on_fail_action = @OnFailAction,
                    @on_fail_step_id = @OnFailStepId,
                    @retry_attempts = @RetryAttempts,
                    @retry_interval = @RetryInterval,
                    @output_file_name = @OutputFileName,
                    @flags = @Flags",
                new { JobName = job.Name, step.StepId, step.StepName, step.SubSystem, step.Command, step.DatabaseName,
                      step.DatabaseUserName, step.ProxyName, step.CmdExecSuccessCode,
                      step.OnSuccessAction, step.OnSuccessStepId, step.OnFailAction, step.OnFailStepId,
                      step.RetryAttempts, step.RetryInterval, step.OutputFileName, step.Flags }, tx);
        }

        // The start step can only be set once the steps exist.
        if (job.StartStepId > 1)
            await conn.ExecuteAsync("EXEC msdb.dbo.sp_update_job @job_name = @Name, @start_step_id = @StartStepId",
                new { job.Name, job.StartStepId }, tx);

        // Add schedules
        foreach (var sched in job.Schedules)
        {
            await conn.ExecuteAsync(@"
                EXEC msdb.dbo.sp_add_jobschedule
                    @job_name = @JobName,
                    @name = @ScheduleName,
                    @enabled = @Enabled,
                    @freq_type = @FreqType,
                    @freq_interval = @FreqInterval,
                    @freq_subday_type = @FreqSubdayType,
                    @freq_subday_interval = @FreqSubdayInterval,
                    @freq_relative_interval = @FreqRelativeInterval,
                    @freq_recurrence_factor = @FreqRecurrenceFactor,
                    @active_start_date = @ActiveStartDate,
                    @active_end_date = @ActiveEndDate,
                    @active_start_time = @ActiveStartTimeOfDay,
                    @active_end_time = @ActiveEndTimeOfDay",
                new { JobName = job.Name, sched.ScheduleName, sched.Enabled, sched.FreqType, sched.FreqInterval, sched.FreqSubdayType, sched.FreqSubdayInterval, sched.FreqRelativeInterval, sched.FreqRecurrenceFactor, sched.ActiveStartDate, sched.ActiveEndDate, sched.ActiveStartTimeOfDay, sched.ActiveEndTimeOfDay }, tx);
        }

        // Associate job with this server
        await conn.ExecuteAsync("EXEC msdb.dbo.sp_add_jobserver @job_name = @Name, @server_name = N'(LOCAL)'",
            new { Name = job.Name }, tx);
    }

}
