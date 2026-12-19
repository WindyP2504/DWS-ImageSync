using System;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;

namespace DwsImageSync
{
    public interface ILog
    {
        void Info(string area, string message);
        void Warn(string area, string message);
        void Error(string area, string message, Exception ex = null);
    }

    /// <summary>Daily text log: DwsImageSync-yyyy-MM-dd.txt (next to the exe by default), optional console echo, old files removed.</summary>
    public sealed class FileLog : ILog
    {
        public const string FilePrefix = "DwsImageSync-";
        public const string FileExtension = ".txt";

        private readonly object sync = new object();
        private readonly string folder;
        private readonly int retentionDays;
        private readonly bool echoToConsole;
        private DateTime currentDay = DateTime.MinValue;

        public FileLog(string folder, int retentionDays, bool echoToConsole)
        {
            this.folder = folder;
            this.retentionDays = Math.Max(1, retentionDays);
            this.echoToConsole = echoToConsole;
            Directory.CreateDirectory(folder);
        }

        public void Info(string area, string message) { Write("INFO ", area, message, null); }
        public void Warn(string area, string message) { Write("WARN ", area, message, null); }
        public void Error(string area, string message, Exception ex = null) { Write("ERROR", area, message, ex); }

        private void Write(string level, string area, string message, Exception ex)
        {
            DateTime now = DateTime.Now;
            var line = new StringBuilder();
            line.Append(now.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture))
                .Append(' ').Append(level).Append(" [").Append(area).Append("] ").Append(message);
            if (ex != null) line.Append(" | ").Append(ex.GetType().Name).Append(": ").Append(ex.Message);
            string text = line.ToString();

            lock (sync)
            {
                try
                {
                    if (now.Date != currentDay)
                    {
                        currentDay = now.Date;
                        DeleteOldFiles(now.Date);
                    }
                    File.AppendAllText(PathFor(now),
                        text + Environment.NewLine + (ex != null && level == "ERROR" ? ex + Environment.NewLine : string.Empty),
                        Encoding.UTF8);
                }
                catch (IOException)
                {
                    // Logging must never stop the sync loops.
                }
                catch (UnauthorizedAccessException)
                {
                }

                if (echoToConsole)
                {
                    ConsoleColor old = Console.ForegroundColor;
                    if (level.StartsWith("ERROR", StringComparison.Ordinal)) Console.ForegroundColor = ConsoleColor.Red;
                    else if (level.StartsWith("WARN", StringComparison.Ordinal)) Console.ForegroundColor = ConsoleColor.Yellow;
                    Console.WriteLine(text);
                    Console.ForegroundColor = old;
                }
            }
        }

        public string PathFor(DateTime day)
        {
            return Path.Combine(folder, FilePrefix + day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture) + FileExtension);
        }

        private void DeleteOldFiles(DateTime today)
        {
            try
            {
                // Only our own daily files: the folder is usually the program folder.
                foreach (string file in Directory.GetFiles(folder, FilePrefix + "????-??-??" + FileExtension))
                {
                    DateTime day;
                    if (DateTime.TryParseExact(Path.GetFileNameWithoutExtension(file).Substring(FilePrefix.Length), "yyyy-MM-dd",
                            CultureInfo.InvariantCulture, DateTimeStyles.None, out day) &&
                        day < today.AddDays(-retentionDays))
                    {
                        File.Delete(file);
                    }
                }
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    public sealed class ConsoleLog : ILog
    {
        public void Info(string area, string message) { Console.WriteLine("INFO  [" + area + "] " + message); }
        public void Warn(string area, string message) { Console.WriteLine("WARN  [" + area + "] " + message); }
        public void Error(string area, string message, Exception ex = null)
        {
            Console.WriteLine("ERROR [" + area + "] " + message + (ex == null ? "" : " | " + ex.Message));
        }
    }

    public sealed class NullLog : ILog
    {
        public void Info(string area, string message) { }
        public void Warn(string area, string message) { }
        public void Error(string area, string message, Exception ex = null) { }
    }
}
