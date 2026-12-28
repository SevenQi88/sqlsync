-- ============================================================
-- SqlSync Mismatch Alert Configuration
-- Dedicated recipient list for AG Role Mismatch detection /
-- resolution emails. Replaces the previous behavior where these
-- emails were sent to every enabled per-group EmailReportConfiguration.
--
-- On first run, seeds one row from the first enabled
-- EmailReportConfiguration so upgrade doesn't lose alerts.
-- Run this on the Central SQL Server after the existing scripts.
-- ============================================================
USE SqlSyncDb;
GO

IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'MismatchAlertConfig')
BEGIN
    CREATE TABLE MismatchAlertConfig (
        ConfigId            INT IDENTITY(1,1) PRIMARY KEY,
        IsEnabled           BIT NOT NULL DEFAULT 1,
        ToAddresses         NVARCHAR(1000) NOT NULL,
        CcAddresses         NVARCHAR(1000) NULL,
        MailProfileName     NVARCHAR(255) NOT NULL DEFAULT 'Default',
        EmailSubjectPrefix  NVARCHAR(100) NOT NULL DEFAULT '[SqlSync]',
        Description         NVARCHAR(500) NULL,
        CreatedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        UpdatedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE()
    );
END
GO

-- One-time seed: if the new table is empty AND the legacy per-group config has
-- any enabled rows, copy the first enabled row's recipients in so the operator
-- gets uninterrupted mismatch alerts post-upgrade. They can edit / disable later.
IF NOT EXISTS (SELECT 1 FROM MismatchAlertConfig)
   AND EXISTS  (SELECT 1 FROM EmailReportConfiguration WHERE IsEnabled = 1)
BEGIN
    INSERT INTO MismatchAlertConfig
        (IsEnabled, ToAddresses, CcAddresses, MailProfileName, EmailSubjectPrefix, Description)
    SELECT TOP 1
        1,
        e.ToAddresses,
        e.CcAddresses,
        e.MailProfileName,
        e.EmailSubjectPrefix,
        N'Auto-seeded from EmailReportConfiguration on upgrade. Edit recipients as needed.'
    FROM EmailReportConfiguration e
    WHERE e.IsEnabled = 1
    ORDER BY e.ReportConfigId;
END
GO

PRINT 'MismatchAlertConfig table created (and seeded if applicable).';
GO
