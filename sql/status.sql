-- Read-only status queries for DWS-ImageSync.

-- 1. Work queue by lane and state
SELECT CASE IsBackfill WHEN 1 THEN 'backfill' ELSE 'realtime' END AS Lane,
       CASE Status WHEN 0 THEN '0 New' WHEN 1 THEN '1 ReadyToUpload' WHEN 2 THEN '2 Uploaded'
                   WHEN 3 THEN '3 Done' WHEN 9 THEN '9 Failed' ELSE CONVERT(varchar(3), Status) END AS Status,
       CASE MatchKind WHEN 0 THEN 'Pending' WHEN 1 THEN 'Matched' WHEN 2 THEN 'Unmatched'
                      WHEN 3 THEN 'Corrupt' END AS MatchKind,
       COUNT_BIG(*) AS Files,
       CAST(SUM(FileSize) / 1048576.0 AS decimal(18,1)) AS MB,
       SUM(CASE WHEN DeletedAt IS NULL THEN 1 ELSE 0 END) AS StillOnDisk
FROM dbo.DWS_IMAGE_SYNC
GROUP BY IsBackfill, Status, MatchKind
ORDER BY Lane, Status, MatchKind;

-- 2. Uploads per day (last 14 days)
SELECT CONVERT(date, UploadedAt) AS UploadDay, COUNT_BIG(*) AS Files,
       CAST(SUM(FileSize) / 1073741824.0 AS decimal(18,2)) AS GB
FROM dbo.DWS_IMAGE_SYNC
WHERE UploadedAt >= DATEADD(day, -14, SYSDATETIME())
GROUP BY CONVERT(date, UploadedAt)
ORDER BY UploadDay DESC;

-- 3. Latest failures / retries
SELECT TOP (50) Id, FilePath, Status, RetryCount, NextAttemptAt, LastError, UpdatedAt
FROM dbo.DWS_IMAGE_SYNC
WHERE Status = 9 OR (LastError IS NOT NULL AND DeletedAt IS NULL)
ORDER BY UpdatedAt DESC;

-- 4. Find the S3 link of a parcel
-- SELECT TrackId, Barcodes, CaptureTime, S3Url FROM dbo.DWS_IMAGE_SYNC WHERE Barcodes LIKE N'%00402XG270032%';
