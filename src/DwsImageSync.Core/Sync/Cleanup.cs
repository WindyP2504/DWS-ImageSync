using System;
using System.Globalization;
using System.IO;

namespace DwsImageSync
{
    /// <summary>
    /// Deletes a local image only when its row is Uploaded/Done (verified on S3) and the
    /// file still has the size and LastWriteTime that were uploaded. A file that changed
    /// after upload is queued for upload again instead of being deleted.
    /// </summary>
    public sealed class Cleanup
    {
        private readonly SyncContext ctx;

        public Cleanup(SyncContext ctx)
        {
            this.ctx = ctx;
        }

        public int RunOnce()
        {
            if (!ctx.Settings.Cleanup.DeleteLocalAfterUpload) return 0;
            var batch = ctx.Repository.ClaimForCleanup(50, ctx.Now, TimeSpan.FromMinutes(2));
            foreach (ImageRecord record in batch) Process(record);
            return batch.Count;
        }

        private void Process(ImageRecord record)
        {
            DateTime now = ctx.Now;
            try
            {
                var file = new FileInfo(record.FilePath);
                if (!file.Exists)
                {
                    ctx.Repository.MarkDeleted(record, now);
                    ctx.KnownFiles.Remove(record.FilePath);
                    return;
                }

                DateTime writeTime = Scanner.TruncateToMilliseconds(file.LastWriteTime);
                if (file.Length != record.FileSize || writeTime != record.FileWriteTime)
                {
                    ctx.Repository.RequeueUpload(record, "File changed after upload; uploading again.", now);
                    ctx.Log.Warn("CLEANUP", "File changed after upload, re-uploading instead of deleting: " + record.FilePath);
                    return;
                }

                file.Delete();
                if (!ctx.Repository.MarkDeleted(record, now))
                    ctx.Log.Warn("CLEANUP", "Deleted file but claim was lost: " + record.FilePath);
                ctx.KnownFiles.Remove(record.FilePath);

                if (ctx.Settings.Cleanup.DeleteEmptyFolders) TryDeleteEmptyDayFolder(file.DirectoryName, now);
            }
            catch (Exception ex) when (ex is IOException || ex is UnauthorizedAccessException)
            {
                ctx.Repository.Release(record, now.AddMinutes(1), "Delete failed: " + ex.Message, now);
                ctx.Log.Warn("CLEANUP", "Cannot delete yet (" + ex.Message + "): " + record.FilePath);
            }
        }

        /// <summary>Removes an empty yyyy-MM-dd folder older than yesterday (FTP may still write to recent ones).</summary>
        private void TryDeleteEmptyDayFolder(string folder, DateTime now)
        {
            DateTime date;
            if (!DateTime.TryParseExact(Path.GetFileName(folder), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out date))
                return;
            if (date >= now.Date.AddDays(-1)) return;
            try
            {
                if (Directory.Exists(folder) && !Directory.EnumerateFileSystemEntries(folder).GetEnumerator().MoveNext())
                {
                    Directory.Delete(folder, false);
                    ctx.Log.Info("CLEANUP", "Removed empty folder " + folder);
                }
            }
            catch (IOException)
            {
                // A file arrived or the folder is open; try again next time.
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }
}
