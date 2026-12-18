-- DWS-ImageSync state table. Run once in the WCS database (same DB as WCS_TRACK).
-- Creates only a new table. The service reads WCS_TRACK/WCS_TRACK_HIS and moves finished
-- parcels from WCS_TRACK to WCS_TRACK_HIS (see README, Archive settings).
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
IF OBJECT_ID(N'dbo.DWS_IMAGE_SYNC', N'U') IS NULL
BEGIN
    CREATE TABLE dbo.DWS_IMAGE_SYNC
    (
        Id            BIGINT IDENTITY(1,1) NOT NULL CONSTRAINT PK_DWS_IMAGE_SYNC PRIMARY KEY,
        FilePath      NVARCHAR(400)  NOT NULL,   -- full local path when registered
        FileName      NVARCHAR(260)  NOT NULL,
        DwsIp         VARCHAR(45)    NOT NULL,   -- FTP folder name (DWS IP)
        DeviceName    VARCHAR(40)    NOT NULL,   -- e.g. DWSA1, from appsettings Devices
        FolderDate    DATE           NOT NULL,   -- yyyy-MM-dd folder written by WCS-FTP-DWS
        FileSize      BIGINT         NOT NULL,
        FileWriteTime DATETIME2(3)   NOT NULL,   -- local LastWriteTime, checked again before delete
        Barcodes      NVARCHAR(400)  NULL,       -- codes from file name, joined with |
        CaptureTime   DATETIME2(0)   NULL,       -- yyyyMMddHHmmss from file name (DWS clock)
        IsBackfill    BIT            NOT NULL,   -- 1 = old image (no WMS by default, lower priority)
        MatchKind     TINYINT        NOT NULL CONSTRAINT DF_DWS_IMAGE_SYNC_MatchKind DEFAULT (0),
                                                 -- 0 Pending, 1 Matched, 2 Unmatched, 3 Corrupt
        TrackId       BIGINT         NULL,       -- WCS_TRACK / WCS_TRACK_HIS Id
        Status        TINYINT        NOT NULL CONSTRAINT DF_DWS_IMAGE_SYNC_Status DEFAULT (0),
                                                 -- 0 New, 1 ReadyToUpload, 2 Uploaded, 3 Done (WMS sent/skipped), 9 Failed
        MatchAttempts INT            NOT NULL CONSTRAINT DF_DWS_IMAGE_SYNC_MatchAttempts DEFAULT (0),
        RetryCount    INT            NOT NULL CONSTRAINT DF_DWS_IMAGE_SYNC_RetryCount DEFAULT (0),
        NextAttemptAt DATETIME2(3)   NOT NULL,
        ClaimToken    UNIQUEIDENTIFIER NULL,
        ClaimUntil    DATETIME2(3)   NULL,
        FileMd5       CHAR(32)       NULL,
        ObjectKey     NVARCHAR(700)  NULL,
        S3Url         NVARCHAR(1000) NULL,
        LastError     NVARCHAR(1000) NULL,
        CreatedAt     DATETIME2(3)   NOT NULL,
        UpdatedAt     DATETIME2(3)   NOT NULL,
        UploadedAt    DATETIME2(3)   NULL,
        WmsSentAt     DATETIME2(3)   NULL,
        DeletedAt     DATETIME2(3)   NULL        -- local file removed after verified upload
    );

    -- A path is active until its file is deleted; the same name may arrive again later.
    CREATE UNIQUE INDEX UX_DWS_IMAGE_SYNC_ActivePath
        ON dbo.DWS_IMAGE_SYNC(FilePath) WHERE DeletedAt IS NULL;
    -- Match, upload and cleanup queues only touch rows whose file is still on disk.
    CREATE INDEX IX_DWS_IMAGE_SYNC_Queue
        ON dbo.DWS_IMAGE_SYNC(Status, IsBackfill, NextAttemptAt)
        INCLUDE (ClaimUntil, FolderDate, FileSize) WHERE DeletedAt IS NULL;
    -- WMS queue: uploaded rows, whether or not the local file was already deleted.
    CREATE INDEX IX_DWS_IMAGE_SYNC_WmsQueue
        ON dbo.DWS_IMAGE_SYNC(NextAttemptAt) INCLUDE (ClaimUntil, IsBackfill) WHERE Status = 2;
    CREATE INDEX IX_DWS_IMAGE_SYNC_Uploaded
        ON dbo.DWS_IMAGE_SYNC(UploadedAt) INCLUDE (FileSize, MatchKind) WHERE UploadedAt IS NOT NULL;
    CREATE INDEX IX_DWS_IMAGE_SYNC_Track
        ON dbo.DWS_IMAGE_SYNC(TrackId) WHERE TrackId IS NOT NULL;
END;
GO
