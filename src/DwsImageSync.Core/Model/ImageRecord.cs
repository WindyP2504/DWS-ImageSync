using System;

namespace DwsImageSync
{
    public enum SyncStatus : byte
    {
        New = 0,
        ReadyToUpload = 1,
        Uploaded = 2,
        Done = 3,
        Failed = 9
    }

    public enum MatchKind : byte
    {
        Pending = 0,
        Matched = 1,
        Unmatched = 2,
        Corrupt = 3
    }

    public enum WorkLane
    {
        Realtime,
        Backfill
    }

    public sealed class ImageRecord
    {
        public long Id { get; set; }
        public string FilePath { get; set; }
        public string FileName { get; set; }
        public string DwsIp { get; set; }
        public string DeviceName { get; set; }
        public DateTime FolderDate { get; set; }
        public long FileSize { get; set; }
        public DateTime FileWriteTime { get; set; }
        public string Barcodes { get; set; }
        public DateTime? CaptureTime { get; set; }
        public bool IsBackfill { get; set; }
        public MatchKind MatchKind { get; set; }
        public long? TrackId { get; set; }
        public SyncStatus Status { get; set; }
        public int MatchAttempts { get; set; }
        public int RetryCount { get; set; }
        public DateTime NextAttemptAt { get; set; }
        public Guid? ClaimToken { get; set; }
        public string FileMd5 { get; set; }
        public string ObjectKey { get; set; }
        public string S3Url { get; set; }
        public string LastError { get; set; }
        public DateTime CreatedAt { get; set; }
        public DateTime? UploadedAt { get; set; }
        public DateTime? DeletedAt { get; set; }

        /// <summary>Day used in the object key: capture time from the name, else the FTP folder date.</summary>
        public DateTime KeyDay
        {
            get { return (CaptureTime ?? FolderDate).Date; }
        }
    }

    /// <summary>WCS parcel row that an image was matched to.</summary>
    public sealed class TrackInfo
    {
        public long Id { get; set; }
        public string Barcode { get; set; }
        public int? Weight { get; set; }
        public int? Volume { get; set; }
        public int? Length { get; set; }
        public int? Width { get; set; }
        public int? Height { get; set; }
        public string DwsCode { get; set; }
        public DateTime? CreateTime { get; set; }
        public string Source { get; set; }
    }

    public sealed class SyncSummary
    {
        public long RealtimeWaiting { get; set; }
        public long BackfillWaiting { get; set; }
        public long BackfillWaitingBytes { get; set; }
        public long UploadedNotDeleted { get; set; }
        public long Failed { get; set; }
        public long UploadedLastInterval { get; set; }
        public long UploadedBytesLastInterval { get; set; }
        public long UnmatchedToday { get; set; }
        public long CorruptToday { get; set; }
        public long UploadedToday { get; set; }
    }
}
