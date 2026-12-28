using Dapper;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Logging;
using SqlSync.Core.DTOs;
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

            var excludes = GetExcludeList(config.ExcludeJobList);
            var primaryJobs = await GetJobsAsync(primConn);
            var secondaryJobs = (await GetJobsAsync(secConn))
                .GroupBy(j => j.Name, StringComparer.OrdinalIgnoreCase)
                .ToDictionary(g => g.Key, g => g.First(), StringComparer.OrdinalIgnoreCase);
            var secondaryLogins = (await secConn.QueryAsync<string>("SELECT name FROM sys.server_principals"))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);

            foreach (var job in primaryJobs)
            {
                if (excludes.Contains(job.Name)) { result.ObjectsSkipped++; continue; }

                try
                {
                    if (secondaryJobs.TryGetValue(job.Name, out var secJob))
                    {
                        // The owner the job would get on the secondary (falls back to sa if the login is missing there).
                        var expectedOwner = secondaryLogins.Contains(job.OwnerLoginName) ? job.OwnerLoginName : "sa";
                        var differences = CompareJobs(job, secJob, expectedOwner);

                        if (differences.Count == 0)
                        {
                            // Identical — leave the secondary's job (and its history) untouched.
                            result.ObjectsUnchanged++;
                            continue;
                        }

                        // Different — drop and recreate so the definition matches the primary.
                        await secConn.ExecuteAsync(
                            "EXEC msdb.dbo.sp_delete_job @job_name = @Name, @delete_unused_schedule = 1",
                            new { Name = job.Name });
                        await CreateJobAsync(secConn, job, expectedOwner);
                        result.ObjectsUpdated++;
                        result.Messages.Add($"Updated job: {job.Name} ({string.Join("; ", differences)})");
                    }
                    else
                    {
                        var owner = secondaryLogins.Contains(job.OwnerLoginName) ? job.OwnerLoginName : "sa";
                        await CreateJobAsync(secConn, job, owner);
                        result.ObjectsCreated++;
                        result.Messages.Add($"Created job: {job.Name}");
                    }
                }
                catch (Exception ex)
                {
                    result.ObjectsFailed++;
                    result.Messages.Add($"Failed job [{job.Name}]: {ex.Message}");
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

    // Returns a short description of every difference; an empty list means the jobs are identical.
    private static List<string> CompareJobs(JobInfo prim, JobInfo sec, string expectedOwner)
    {
        var diffs = new List<string>();

        if (prim.Enabled != sec.Enabled) diffs.Add("enabled state");
        if (!SameText(prim.Description, sec.Description)) diffs.Add("description");
        if (!string.Equals(expectedOwner, sec.OwnerLoginName, StringComparison.OrdinalIgnoreCase)) diffs.Add("owner");
        if (!string.Equals(prim.CategoryName, sec.CategoryName, StringComparison.OrdinalIgnoreCase)) diffs.Add("category");
        if (prim.NotifyLevelEmail != sec.NotifyLevelEmail) diffs.Add("email notification level");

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

    private async Task<List<JobInfo>> GetJobsAsync(SqlConnection conn)
    {
        const string jobSql = @"
            SELECT j.job_id AS JobId, j.name AS Name, j.description AS Description,
                   j.enabled AS Enabled, j.notify_level_email AS NotifyLevelEmail,
                   COALESCE(l.name, 'sa') AS OwnerLoginName, c.name AS CategoryName
            FROM msdb.dbo.sysjobs j
            LEFT JOIN sys.server_principals l ON j.owner_sid = l.sid
            JOIN msdb.dbo.syscategories c ON j.category_id = c.category_id
            ORDER BY j.name";

        const string stepSql = @"
            SELECT step_id AS StepId, step_name AS StepName, subsystem AS SubSystem,
                   command AS Command, database_name AS DatabaseName,
                   on_success_action AS OnSuccessAction, on_fail_action AS OnFailAction,
                   on_success_step_id AS OnSuccessStepId, on_fail_step_id AS OnFailStepId,
                   retry_attempts AS RetryAttempts, retry_interval AS RetryInterval,
                   output_file_name AS OutputFileName, flags AS Flags
            FROM msdb.dbo.sysjobsteps WHERE job_id = @JobId ORDER BY step_id";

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

    private async Task CreateJobAsync(SqlConnection conn, JobInfo job, string ownerLogin)
    {
        // Ensure category exists
        await conn.ExecuteAsync(@"
            IF NOT EXISTS (SELECT 1 FROM msdb.dbo.syscategories WHERE name = @Name AND category_class = 1)
                EXEC msdb.dbo.sp_add_category @class = N'JOB', @type = N'LOCAL', @name = @Name",
            new { Name = job.CategoryName });

        // Add job — mirror the enabled state from the primary
        await conn.ExecuteAsync(@"
            EXEC msdb.dbo.sp_add_job
                @job_name = @Name,
                @description = @Description,
                @enabled = @Enabled,
                @owner_login_name = @OwnerLogin,
                @category_name = @CategoryName,
                @notify_level_email = @NotifyLevelEmail",
            new { Name = job.Name, Description = job.Description ?? "", Enabled = job.Enabled ? 1 : 0, OwnerLogin = ownerLogin, CategoryName = job.CategoryName, NotifyLevelEmail = job.NotifyLevelEmail });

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
                    @on_success_action = @OnSuccessAction,
                    @on_success_step_id = @OnSuccessStepId,
                    @on_fail_action = @OnFailAction,
                    @on_fail_step_id = @OnFailStepId,
                    @retry_attempts = @RetryAttempts,
                    @retry_interval = @RetryInterval,
                    @output_file_name = @OutputFileName,
                    @flags = @Flags",
                new { JobName = job.Name, step.StepId, step.StepName, step.SubSystem, step.Command, step.DatabaseName,
                      step.OnSuccessAction, step.OnSuccessStepId, step.OnFailAction, step.OnFailStepId,
                      step.RetryAttempts, step.RetryInterval, step.OutputFileName, step.Flags });
        }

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
                new { JobName = job.Name, sched.ScheduleName, sched.Enabled, sched.FreqType, sched.FreqInterval, sched.FreqSubdayType, sched.FreqSubdayInterval, sched.FreqRelativeInterval, sched.FreqRecurrenceFactor, sched.ActiveStartDate, sched.ActiveEndDate, sched.ActiveStartTimeOfDay, sched.ActiveEndTimeOfDay });
        }

        // Associate job with this server
        await conn.ExecuteAsync("EXEC msdb.dbo.sp_add_jobserver @job_name = @Name, @server_name = N'(LOCAL)'",
            new { Name = job.Name });
    }

    private HashSet<string> GetExcludeList(string? json) =>
        string.IsNullOrWhiteSpace(json)
            ? new HashSet<string>(StringComparer.OrdinalIgnoreCase)
            : new HashSet<string>(System.Text.Json.JsonSerializer.Deserialize<List<string>>(json) ?? new(), StringComparer.OrdinalIgnoreCase);
}
