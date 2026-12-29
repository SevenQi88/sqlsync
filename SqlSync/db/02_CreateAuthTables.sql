-- ============================================================
-- SqlSync Authentication Tables
-- Run this on the Central SQL Server after 01_CreateCentralDb.sql
-- ============================================================
USE SqlSyncDb;
GO

-- ============================================================
-- 1. AppUsers — Application user accounts
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'AppUsers')
BEGIN
    CREATE TABLE AppUsers (
        UserId              INT IDENTITY(1,1) PRIMARY KEY,
        Username            NVARCHAR(100) NOT NULL UNIQUE,
        DisplayName         NVARCHAR(200) NOT NULL,
        PasswordHash        NVARCHAR(200) NOT NULL,
        Role                NVARCHAR(20) NOT NULL DEFAULT 'User'
                            CONSTRAINT CK_AppUsers_Role CHECK (Role IN ('SysAdmin','User')),
        IsActive            BIT NOT NULL DEFAULT 1,
        CreatedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        LastLoginAt         DATETIME2 NULL,
        WindowsSid          NVARCHAR(184) NULL,
        IsWindowsGroup      BIT NOT NULL DEFAULT 0
    );
END
GO

-- Migrate existing AppUsers: add the columns for Active Directory sign-in if missing.
-- WindowsSid is set when the record is an AD user or group instead of a user with a password.
IF COL_LENGTH('AppUsers', 'WindowsSid') IS NULL
    ALTER TABLE AppUsers ADD WindowsSid NVARCHAR(184) NULL;
IF COL_LENGTH('AppUsers', 'IsWindowsGroup') IS NULL
    ALTER TABLE AppUsers ADD IsWindowsGroup BIT NOT NULL DEFAULT 0;
GO

-- ============================================================
-- 2. UserSyncGroupAccess — User-to-SyncGroup access mapping
-- ============================================================
IF NOT EXISTS (SELECT * FROM sys.tables WHERE name = 'UserSyncGroupAccess')
BEGIN
    CREATE TABLE UserSyncGroupAccess (
        AccessId            INT IDENTITY(1,1) PRIMARY KEY,
        UserId              INT NOT NULL REFERENCES AppUsers(UserId),
        GroupId             INT NOT NULL REFERENCES SyncGroups(GroupId),
        GrantedAt           DATETIME2 NOT NULL DEFAULT GETUTCDATE(),
        CONSTRAINT UQ_UserSyncGroupAccess UNIQUE (UserId, GroupId)
    );
END
GO

-- ============================================================
-- Default SysAdmin account (admin, password from DefaultAdmin:Password) is seeded
-- automatically at application startup by AuthService.
-- Change this password immediately after first login.
-- ============================================================
GO

PRINT 'Auth tables created successfully.';
GO
