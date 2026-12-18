-- OPTIONAL. Speeds up image -> parcel matching on large WCS_TRACK_HIS tables.
-- Matching filters by CREATE_TIME window and BARCODE. Review with the WCS owner
-- and run in a maintenance window: building an index on a big table takes time
-- and locks. Nothing here changes data.
SET ANSI_NULLS ON;
SET QUOTED_IDENTIFIER ON;
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_WCS_TRACK_HIS_CREATE_TIME'
               AND object_id = OBJECT_ID(N'dbo.WCS_TRACK_HIS'))
    CREATE INDEX IX_WCS_TRACK_HIS_CREATE_TIME ON dbo.WCS_TRACK_HIS(CREATE_TIME) INCLUDE (BARCODE);
GO
IF NOT EXISTS (SELECT 1 FROM sys.indexes WHERE name = N'IX_WCS_TRACK_CREATE_TIME'
               AND object_id = OBJECT_ID(N'dbo.WCS_TRACK'))
    CREATE INDEX IX_WCS_TRACK_CREATE_TIME ON dbo.WCS_TRACK(CREATE_TIME) INCLUDE (BARCODE);
GO
