using System;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.ServiceProcess;
using System.Text;

namespace DwsImageSync.Monitor
{
    public enum RunnerKind { None, ScheduledTask, WindowsService }

    public sealed class RunnerState
    {
        public RunnerKind Kind;
        public bool ProcessRunning;
        public string Detail;
    }

    /// <summary>
    /// Finds how DwsImageSync is installed (task "DwsImageSync" or Windows Service) and starts/stops it.
    /// Start/stop of a task or service created by an administrator needs this window to run as administrator.
    /// </summary>
    public static class RunnerControl
    {
        public const string Name = "DwsImageSync";

        public static RunnerState Query()
        {
            var state = new RunnerState
            {
                ProcessRunning = Process.GetProcessesByName(Name).Length > 0
            };

            ServiceController service = ServiceController.GetServices().FirstOrDefault(s => s.ServiceName == Name);
            if (service != null)
            {
                using (service)
                {
                    state.Kind = RunnerKind.WindowsService;
                    state.Detail = "Windows Service: " + service.Status;
                }
                return state;
            }

            string output, error;
            int code = Run("schtasks.exe", "/Query /TN " + Name + " /FO CSV /NH", out output, out error);
            if (code == 0 && output.Trim().Length > 0)
            {
                state.Kind = RunnerKind.ScheduledTask;
                string[] parts = output.Trim().Split(new[] { "\",\"" }, StringSplitOptions.None);
                state.Detail = "Task Scheduler: " + (parts.Length >= 3 ? parts[2].Trim('"', '\r', '\n') : "?");
                return state;
            }

            state.Kind = RunnerKind.None;
            state.Detail = state.ProcessRunning ? "đang chạy bằng tay (console)" : "chưa cài task / service";
            return state;
        }

        /// <summary>Returns null on success, otherwise the error to show.</summary>
        public static string Start(RunnerKind kind)
        {
            try
            {
                if (kind == RunnerKind.WindowsService)
                {
                    using (var service = new ServiceController(Name))
                    {
                        if (service.Status != ServiceControllerStatus.Running) service.Start();
                    }
                    return null;
                }
                // Enable first: Stop disables the task so its 5-minute watchdog trigger does not restart it.
                if (kind == RunnerKind.ScheduledTask) return Schtasks("/Change /TN " + Name + " /ENABLE") ?? Schtasks("/Run /TN " + Name);
                return "Chưa cài task hoặc service. Chạy scripts\\Install-Task.ps1 (Administrator).";
            }
            catch (Exception ex)
            {
                return Explain(ex.Message);
            }
        }

        public static string Stop(RunnerKind kind)
        {
            try
            {
                if (kind == RunnerKind.WindowsService)
                {
                    using (var service = new ServiceController(Name))
                    {
                        if (service.Status != ServiceControllerStatus.Stopped) service.Stop();
                    }
                    return null;
                }
                // End alone is undone by the watchdog trigger within 5 minutes, so disable the task too.
                if (kind == RunnerKind.ScheduledTask) return Schtasks("/Change /TN " + Name + " /DISABLE") ?? Schtasks("/End /TN " + Name);
                return "Chưa cài task hoặc service: không có gì để dừng.";
            }
            catch (Exception ex)
            {
                return Explain(ex.Message);
            }
        }

        private static string Schtasks(string arguments)
        {
            string output, error;
            int code = Run("schtasks.exe", arguments, out output, out error);
            return code == 0 ? null : Explain((error.Trim().Length > 0 ? error : output).Trim());
        }

        private static string Explain(string message)
        {
            if (message.IndexOf("denied", StringComparison.OrdinalIgnoreCase) >= 0 ||
                message.IndexOf("từ chối", StringComparison.OrdinalIgnoreCase) >= 0)
                return message + Environment.NewLine + "Mở lại cửa sổ này bằng Run as administrator.";
            return message;
        }

        public static int Run(string file, string arguments, out string output, out string error)
        {
            var info = new ProcessStartInfo(file, arguments)
            {
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8
            };
            if (!string.Equals(file, "schtasks.exe", StringComparison.OrdinalIgnoreCase))
            {
                info.WorkingDirectory = Path.GetDirectoryName(Path.GetFullPath(file));
            }
            else
            {
                // schtasks writes in the console code page.
                info.StandardOutputEncoding = Encoding.Default;
                info.StandardErrorEncoding = Encoding.Default;
            }
            using (Process process = Process.Start(info))
            {
                var stdout = process.StandardOutput.ReadToEndAsync();
                var stderr = process.StandardError.ReadToEndAsync();
                if (!process.WaitForExit(120000))
                {
                    try { process.Kill(); } catch (InvalidOperationException) { }
                    output = stdout.IsCompleted ? stdout.Result : "";
                    error = "Quá 120 giây không xong.";
                    return -1;
                }
                output = stdout.Result;
                error = stderr.Result;
                return process.ExitCode;
            }
        }
    }
}
