-- Optional: SQL rights for the Windows account that runs the DwsImageSync service.
-- Skip this if that account is already sysadmin / db_owner on the WCS database.
-- Run in the WCS database (same DB as WCS_TRACK), after 01_DWS_IMAGE_SYNC.sql.
-- Change @Login: NT AUTHORITY\SYSTEM when the service runs as LocalSystem (default),
-- otherwise DOMAIN\user or MACHINE\user given to Install-Service.ps1 -Credential.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
SET NOCOUNT ON;
DECLARE @Login SYSNAME = N'NT AUTHORITY\SYSTEM';

DECLARE @q SYSNAME = QUOTENAME(@Login);
DECLARE @sql NVARCHAR(MAX) = N'';
IF SUSER_ID(@Login) IS NULL
    SET @sql += N'CREATE LOGIN ' + @q + N' FROM WINDOWS;' + CHAR(10);
IF NOT EXISTS (SELECT 1 FROM sys.database_principals WHERE sid = SUSER_SID(@Login))
    SET @sql += N'CREATE USER ' + @q + N' FOR LOGIN ' + @q + N';' + CHAR(10);
EXEC sys.sp_executesql @sql;

DECLARE @user SYSNAME = (SELECT name FROM sys.database_principals WHERE sid = SUSER_SID(@Login));
DECLARE @u SYSNAME = QUOTENAME(@user);
SET @sql =
    -- state table of the service
    N'GRANT SELECT, INSERT, UPDATE, DELETE ON dbo.DWS_IMAGE_SYNC TO ' + @u + N';' + CHAR(10) +
    -- matching (read), archiving (SEND_STATUS / ACTUAL_DEST / SORT_STATE update, then move)
    N'GRANT SELECT, UPDATE, DELETE ON dbo.WCS_TRACK TO ' + @u + N';' + CHAR(10) +
    -- ALTER is needed for SET IDENTITY_INSERT (rows keep their Id in WCS_TRACK_HIS)
    N'GRANT SELECT, INSERT, ALTER ON dbo.WCS_TRACK_HIS TO ' + @u + N';' + CHAR(10) +
    N'GRANT SELECT ON dbo.WCS_PARCEL_FRAME TO ' + @u + N';' + CHAR(10);
IF OBJECT_ID(N'dbo.WCS_MEASUREMENT_UPLOAD', N'U') IS NOT NULL   -- only for Measurement.UpdateImageUrlsJson
    SET @sql += N'GRANT SELECT, UPDATE ON dbo.WCS_MEASUREMENT_UPLOAD TO ' + @u + N';' + CHAR(10);
EXEC sys.sp_executesql @sql;

SELECT @user AS DatabaseUser, OBJECT_NAME(major_id) AS TableName, permission_name AS Permission
FROM sys.database_permissions
WHERE grantee_principal_id = DATABASE_PRINCIPAL_ID(@user) AND class = 1
ORDER BY TableName, Permission;
