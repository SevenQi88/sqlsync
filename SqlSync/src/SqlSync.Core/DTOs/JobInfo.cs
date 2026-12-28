namespace SqlSync.Core.DTOs;

public class JobInfo
{
    public Guid JobId { get; set; }
    public string Name { get; set; } = string.Empty;
    public string? Description { get; set; }
    public bool Enabled { get; set; }
    public string OwnerLoginName { get; set; } = string.Empty;
    public string CategoryName { get; set; } = "Uncategorized";
    public int StartStepId { get; set; } = 1;
    public int DeleteLevel { get; set; }
    public int NotifyLevelEventlog { get; set; }
    public int NotifyLevelEmail { get; set; }
    public int NotifyLevelNetsend { get; set; }
    public int NotifyLevelPage { get; set; }
    public string? EmailOperator { get; set; }
    public string? NetsendOperator { get; set; }
    public string? PageOperator { get; set; }
    public List<JobStepInfo> Steps { get; set; } = new();
    public List<JobScheduleInfo> Schedules { get; set; } = new();
}

public class JobStepInfo
{
    public int StepId { get; set; }
    public string StepName { get; set; } = string.Empty;
    public string SubSystem { get; set; } = "TSQL";
    public string Command { get; set; } = string.Empty;
    public string? DatabaseName { get; set; }
    public string? DatabaseUserName { get; set; }
    public string? ProxyName { get; set; }
    public int CmdExecSuccessCode { get; set; }
    public int OnSuccessAction { get; set; }
    public int OnFailAction { get; set; }
    public int OnSuccessStepId { get; set; }   // target step when OnSuccessAction = 4 (go to step)
    public int OnFailStepId { get; set; }      // target step when OnFailAction = 4 (go to step)
    public int RetryAttempts { get; set; }
    public int RetryInterval { get; set; }
    public string? OutputFileName { get; set; }
    public int Flags { get; set; }
}

public class JobScheduleInfo
{
    public string ScheduleName { get; set; } = string.Empty;
    public bool Enabled { get; set; }
    public int FreqType { get; set; }
    public int FreqInterval { get; set; }
    public int FreqSubdayType { get; set; }
    public int FreqSubdayInterval { get; set; }
    public int FreqRelativeInterval { get; set; }
    public int FreqRecurrenceFactor { get; set; }
    public int ActiveStartDate { get; set; }
    public int ActiveEndDate { get; set; }
    public int ActiveStartTimeOfDay { get; set; }
    public int ActiveEndTimeOfDay { get; set; }
}
