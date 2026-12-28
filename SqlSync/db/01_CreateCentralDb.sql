-- ============================================================
-- SqlSync Central Database Schema
-- Run this on the Central SQL Server before starting the app
-- ============================================================
USE master;
GO

IF NOT EXISTS (SELECT name FROM sys.databases WHERE name = N'SqlSyncDb')
BEGIN
    CREATE DATABASE SqlSyncDb;
END
GO

USE SqlSyncDb;
GO

-- ============================================================
-- 1. SqlInstances — Registered SQL Server instances
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SqlInstances')
BEGIN
    CREATE TABLE SqlInstances (
        InstanceId          INT IDENTITY(1,1) PRIMARY KEY,
        InstanceName        NVARCHAR(255) NOT NULL,
        Description         NVARCHAR(500) NULL,
        ConnectionString    NVARCHAR(1000) NOT NULL,
        Role                NVARCHAR(20) NOT NULL DEFAULT 'Secondary'
                            CONSTRAINT CK_SqlInstances_Role CHECK (Role IN ('Primary','Secondary')),
        IsActive            BIT NOT NULL DEFAULT 1,
        CreatedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        UpdatedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        CreatedByUserId     INT NULL
    );
END
GO

-- Migrate existing SqlInstances: add CreatedByUserId if missing
IF EXISTS (SELECT * FROM sys.tables WHERE name = 'SqlInstances')
   AND NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SqlInstances') AND name = 'CreatedByUserId')
BEGIN
    ALTER TABLE SqlInstances ADD CreatedByUserId INT NULL;
END
GO

-- ============================================================
-- 2. SyncGroups — One Primary maps to many Secondaries
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncGroups')
BEGIN
    CREATE TABLE SyncGroups (
        GroupId             INT IDENTITY(1,1) PRIMARY KEY,
        GroupName           NVARCHAR(255) NOT NULL,
        Description         NVARCHAR(500) NULL,
        PrimaryInstanceId   INT NOT NULL REFERENCES SqlInstances(InstanceId),
        IsActive            BIT NOT NULL DEFAULT 1,
        CreatedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        CreatedByUserId     INT NULL
    );
END
GO

-- Migrate existing SyncGroups: add CreatedByUserId if missing
IF EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncGroups')
   AND NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SyncGroups') AND name = 'CreatedByUserId')
BEGIN
    ALTER TABLE SyncGroups ADD CreatedByUserId INT NULL;
END
GO

-- ============================================================
-- 3. SyncGroupMembers — Secondary instances per group
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncGroupMembers')
BEGIN
    CREATE TABLE SyncGroupMembers (
        MemberId            INT IDENTITY(1,1) PRIMARY KEY,
        GroupId             INT NOT NULL REFERENCES SyncGroups(GroupId),
        SecondaryInstanceId INT NOT NULL REFERENCES SqlInstances(InstanceId),
        SyncOrder           INT NOT NULL DEFAULT 1
    );
END
GO

-- ============================================================
-- 4. SyncConfiguration — Per-group sync settings
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncConfiguration')
BEGIN
    CREATE TABLE SyncConfiguration (
        ConfigId            INT IDENTITY(1,1) PRIMARY KEY,
        GroupId             INT NOT NULL REFERENCES SyncGroups(GroupId),
        SyncLogins          BIT NOT NULL DEFAULT 1,
        SyncServerRoles     BIT NOT NULL DEFAULT 1,
        SyncOperators       BIT NOT NULL DEFAULT 1,
        SyncAlerts          BIT NOT NULL DEFAULT 1,
        SyncJobs            BIT NOT NULL DEFAULT 1,
        SyncDatabaseMail    BIT NOT NULL DEFAULT 1,
        SyncLinkedServers   BIT NOT NULL DEFAULT 1,
        ScheduleType        NVARCHAR(50) NOT NULL DEFAULT 'WindowsService',
        IntervalMinutes     INT NOT NULL DEFAULT 60,
        ExcludeLoginList    NVARCHAR(MAX) NULL,
        ExcludeJobList      NVARCHAR(MAX) NULL
    );
END
GO

-- Migrate existing SyncConfiguration: add SyncLinkedServers if missing
IF EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncConfiguration')
   AND NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('SyncConfiguration') AND name = 'SyncLinkedServers')
BEGIN
    ALTER TABLE SyncConfiguration ADD SyncLinkedServers BIT NOT NULL DEFAULT 1;
END
GO

-- ============================================================
-- 5. SyncHistory — Sync run log
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncHistory')
BEGIN
    CREATE TABLE SyncHistory (
        HistoryId           INT IDENTITY(1,1) PRIMARY KEY,
        GroupId             INT NOT NULL REFERENCES SyncGroups(GroupId),
        SyncType            NVARCHAR(50) NOT NULL,
        TriggerType         NVARCHAR(50) NOT NULL,
        StartedAt           DATETIME2 NOT NULL,
        CompletedAt         DATETIME2 NULL,
        Status              NVARCHAR(50) NOT NULL,
        Summary             NVARCHAR(MAX) NULL,
        ErrorMessage        NVARCHAR(MAX) NULL
    );
END
GO

-- ============================================================
-- 6. SyncHistoryDetail — Item-level sync result
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'SyncHistoryDetail')
BEGIN
    CREATE TABLE SyncHistoryDetail (
        DetailId            INT IDENTITY(1,1) PRIMARY KEY,
        HistoryId           INT NOT NULL REFERENCES SyncHistory(HistoryId),
        TargetInstanceId    INT NOT NULL REFERENCES SqlInstances(InstanceId),
        ObjectType          NVARCHAR(50) NULL,
        ObjectName          NVARCHAR(255) NULL,
        Action              NVARCHAR(50) NULL,
        Message             NVARCHAR(MAX) NULL
    );
END
GO

-- Indexes for the history pages and purge (also added to existing databases)
IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('SyncHistory') AND name = 'IX_SyncHistory_StartedAt')
BEGIN
    CREATE INDEX IX_SyncHistory_StartedAt ON SyncHistory (StartedAt DESC);
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('SyncHistory') AND name = 'IX_SyncHistory_GroupId_StartedAt')
BEGIN
    CREATE INDEX IX_SyncHistory_GroupId_StartedAt ON SyncHistory (GroupId, StartedAt DESC);
END
GO

IF NOT EXISTS (SELECT * FROM sys.indexes WHERE object_id = OBJECT_ID('SyncHistoryDetail') AND name = 'IX_SyncHistoryDetail_HistoryId')
BEGIN
    CREATE INDEX IX_SyncHistoryDetail_HistoryId ON SyncHistoryDetail (HistoryId);
END
GO

-- ============================================================
-- 7. EmailReportConfiguration — Per-group email settings
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'EmailReportConfiguration')
BEGIN
    CREATE TABLE EmailReportConfiguration (
        ReportConfigId      INT IDENTITY(1,1) PRIMARY KEY,
        GroupId             INT NOT NULL REFERENCES SyncGroups(GroupId),
        IsEnabled           BIT NOT NULL DEFAULT 1,
        SendOnFailureOnly   BIT NOT NULL DEFAULT 0,
        SendAfterEachSync   BIT NOT NULL DEFAULT 1,
        SendDailySummary    BIT NOT NULL DEFAULT 1,
        DailySummaryTime    TIME NOT NULL DEFAULT '08:00:00',
        ToAddresses         NVARCHAR(1000) NOT NULL,
        CcAddresses         NVARCHAR(1000) NULL,
        MailProfileName     NVARCHAR(255) NOT NULL DEFAULT 'Default',
        EmailSubjectPrefix  NVARCHAR(100) NOT NULL DEFAULT '[SqlSync]',
        CreatedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        UpdatedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE()
    );
END
GO

-- ============================================================
-- 8. EmailReportHistory — Sent email log
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'EmailReportHistory')
BEGIN
    CREATE TABLE EmailReportHistory (
        EmailReportId       INT IDENTITY(1,1) PRIMARY KEY,
        GroupId             INT NOT NULL REFERENCES SyncGroups(GroupId),
        HistoryId           INT NULL REFERENCES SyncHistory(HistoryId),
        ReportType          NVARCHAR(50) NOT NULL,
        SentAt              DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        ToAddresses         NVARCHAR(1000) NULL,
        Subject             NVARCHAR(500) NULL,
        Status              NVARCHAR(50) NOT NULL,
        ErrorMessage        NVARCHAR(MAX) NULL
    );
END
GO

-- ============================================================
-- 9. AgRoleMismatchLog — AG role vs configured role tracking
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'AgRoleMismatchLog')
BEGIN
    CREATE TABLE AgRoleMismatchLog (
        MismatchId             INT IDENTITY(1,1) PRIMARY KEY,
        InstanceId             INT NOT NULL REFERENCES SqlInstances(InstanceId),
        ConfiguredRole         NVARCHAR(20) NOT NULL,
        ActualAgRole           NVARCHAR(20) NOT NULL,
        DetectedAt             DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        ResolvedAt             DATETIME2 NULL,
        IsResolved             BIT NOT NULL DEFAULT 0,
        AlertEmailSentDate     DATE NULL,
        ResolutionEmailSentAt  DATETIME2 NULL
    );
END
GO

-- Migrate existing AgRoleMismatchLog: add ResolutionEmailSentAt if missing
IF EXISTS (SELECT * FROM sys.tables WHERE name = 'AgRoleMismatchLog')
   AND NOT EXISTS (SELECT * FROM sys.columns WHERE object_id = OBJECT_ID('AgRoleMismatchLog') AND name = 'ResolutionEmailSentAt')
BEGIN
    ALTER TABLE AgRoleMismatchLog ADD ResolutionEmailSentAt DATETIME2 NULL;
END
GO

PRINT 'SqlSyncDb schema created successfully.';
GO
