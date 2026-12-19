using System;
using System.Collections.Generic;
using System.Data;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Windows.Forms;

namespace DwsImageSync.Monitor
{
    /// <summary>Read-only status window: runner state, queue, today's counts, latest images, problems and the log.</summary>
    public sealed class MonitorForm : Form
    {
        private const int RefreshSeconds = 5;
        private const int ImageRows = 200;

        private readonly AppSettings settings;
        private readonly string configPath;
        private readonly MonitorQueries queries;
        private readonly string logFolder;

        private readonly Label stateLabel = new Label();
        private readonly Label detailLabel = new Label();
        private readonly Button startButton = new Button();
        private readonly Button stopButton = new Button();
        private readonly Button checkButton = new Button();
        private readonly Button logFolderButton = new Button();
        private readonly Button refreshButton = new Button();
        private readonly TableLayoutPanel tiles = new TableLayoutPanel();
        private readonly Dictionary<string, Label> tileValues = new Dictionary<string, Label>();
        private readonly TabControl tabs = new TabControl();
        private readonly TabPage imagesTab = new TabPage("Ảnh gần đây");
        private readonly TabPage problemsTab = new TabPage("Lỗi / đang thử lại");
        private readonly TabPage logTab = new TabPage("Log hôm nay");
        private readonly TextBox searchBox = new TextBox();
        private readonly DataGridView imagesGrid = NewGrid();
        private readonly DataGridView problemsGrid = NewGrid();
        private readonly TextBox logBox = new TextBox();
        private readonly ToolStripStatusLabel footer = new ToolStripStatusLabel();
        private readonly System.Windows.Forms.Timer timer = new System.Windows.Forms.Timer();

        private RunnerKind runnerKind = RunnerKind.None;
        private int busy;
        private string lastLogText = "";

        public MonitorForm(AppSettings settings, string configPath)
        {
            this.settings = settings;
            this.configPath = configPath;
            queries = new MonitorQueries(settings.ConnectionString);
            logFolder = settings.ResolvePath(settings.Log.Folder);

            Text = "DwsImageSync Monitor";
            Font = new Font("Segoe UI", 9F);
            Width = 1280;
            Height = 800;
            MinimumSize = new Size(900, 560);
            StartPosition = FormStartPosition.CenterScreen;
            try { Icon = Icon.ExtractAssociatedIcon(Application.ExecutablePath); } catch (Exception) { }

            BuildLayout();

            timer.Interval = RefreshSeconds * 1000;
            timer.Tick += (s, e) => RefreshAll();
            Shown += (s, e) => { RefreshAll(); timer.Start(); };
            tabs.SelectedIndexChanged += (s, e) => RefreshAll();
        }

        // ---------------------------------------------------------------- layout

        private void BuildLayout()
        {
            var header = new TableLayoutPanel { Dock = DockStyle.Top, Height = 64, ColumnCount = 2, Padding = new Padding(8, 6, 8, 0) };
            header.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100));
            header.ColumnStyles.Add(new ColumnStyle(SizeType.AutoSize));

            var stateBox = new Panel { Dock = DockStyle.Fill };
            stateLabel.AutoSize = true;
            stateLabel.Font = new Font("Segoe UI", 15F, FontStyle.Bold);
            stateLabel.Location = new Point(0, 0);
            stateLabel.Text = "Đang đọc…";
            detailLabel.AutoSize = true;
            detailLabel.ForeColor = Color.DimGray;
            detailLabel.Location = new Point(2, 34);
            stateBox.Controls.Add(stateLabel);
            stateBox.Controls.Add(detailLabel);

            var buttons = new FlowLayoutPanel { AutoSize = true, Dock = DockStyle.Fill, WrapContents = false, Padding = new Padding(0, 8, 0, 0) };
            SetupButton(startButton, "▶ Chạy", (s, e) => StartRunner());
            SetupButton(stopButton, "■ Dừng", (s, e) => StopRunner());
            SetupButton(checkButton, "Kiểm tra kết nối", (s, e) => RunCheck());
            SetupButton(logFolderButton, "Mở thư mục log", (s, e) => OpenLogFolder());
            SetupButton(refreshButton, "Làm mới", (s, e) => RefreshAll());
            buttons.Controls.AddRange(new Control[] { startButton, stopButton, checkButton, logFolderButton, refreshButton });

            header.Controls.Add(stateBox, 0, 0);
            header.Controls.Add(buttons, 1, 0);

            tiles.Dock = DockStyle.Top;
            tiles.Height = 84;
            tiles.Padding = new Padding(6, 4, 6, 4);
            tiles.RowCount = 1;
            tiles.RowStyles.Add(new RowStyle(SizeType.Percent, 100));
            AddTile("realtime", "Ảnh mới chờ xử lý");
            AddTile("backfill", "Ảnh cũ chờ upload");
            AddTile("wss", "Chờ gửi WSS");
            AddTile("failed", "Lỗi (còn file)");
            AddTile("uploaded", "Hôm nay đã upload");
            AddTile("matched", "Hôm nay ghép được");
            AddTile("unmatched", "Không ghép / hỏng");
            AddTile("sent", "Hôm nay đã gửi WSS");
            AddTile("last", "Upload gần nhất");

            // Images tab: search + grid
            var searchBar = new FlowLayoutPanel { Dock = DockStyle.Top, Height = 34, Padding = new Padding(4, 4, 4, 0) };
            var searchLabel = new Label { Text = "Tìm barcode / tên file:", AutoSize = true, Margin = new Padding(0, 6, 4, 0) };
            searchBox.Width = 260;
            searchBox.KeyDown += (s, e) => { if (e.KeyCode == Keys.Enter) { e.SuppressKeyPress = true; RefreshAll(); } };
            var searchButton = new Button { Text = "Tìm", AutoSize = true };
            searchButton.Click += (s, e) => RefreshAll();
            var clearButton = new Button { Text = "Xóa lọc", AutoSize = true };
            clearButton.Click += (s, e) => { searchBox.Text = ""; RefreshAll(); };
            var hint = new Label { Text = "Chuột phải vào dòng để copy link S3.", AutoSize = true, ForeColor = Color.DimGray, Margin = new Padding(12, 6, 0, 0) };
            searchBar.Controls.AddRange(new Control[] { searchLabel, searchBox, searchButton, clearButton, hint });
            imagesTab.Controls.Add(imagesGrid);
            imagesTab.Controls.Add(searchBar);
            problemsTab.Controls.Add(problemsGrid);

            logBox.Dock = DockStyle.Fill;
            logBox.Multiline = true;
            logBox.ReadOnly = true;
            logBox.ScrollBars = ScrollBars.Both;
            logBox.WordWrap = false;
            logBox.Font = new Font("Consolas", 9F);
            logBox.BackColor = Color.White;
            logTab.Controls.Add(logBox);

            foreach (DataGridView grid in new[] { imagesGrid, problemsGrid })
            {
                grid.ContextMenuStrip = GridMenu(grid);
                grid.CellFormatting += ColorRows;
            }

            tabs.Dock = DockStyle.Fill;
            tabs.TabPages.AddRange(new[] { imagesTab, problemsTab, logTab });

            var status = new StatusStrip();
            footer.Spring = true;
            footer.TextAlign = ContentAlignment.MiddleLeft;
            status.Items.Add(footer);

            Controls.Add(tabs);
            Controls.Add(tiles);
            Controls.Add(header);
            Controls.Add(status);
        }

        private static void SetupButton(Button button, string text, EventHandler click)
        {
            button.Text = text;
            button.AutoSize = true;
            button.Height = 30;
            button.Margin = new Padding(4, 0, 0, 0);
            button.Click += click;
        }

        private void AddTile(string key, string title)
        {
            var panel = new Panel { Dock = DockStyle.Fill, Margin = new Padding(3), BackColor = Color.FromArgb(245, 247, 250), BorderStyle = BorderStyle.FixedSingle };
            var titleLabel = new Label { Text = title, AutoSize = false, Dock = DockStyle.Top, Height = 22, ForeColor = Color.DimGray, Padding = new Padding(4, 4, 0, 0) };
            var value = new Label { Text = "–", AutoSize = false, Dock = DockStyle.Fill, Font = new Font("Segoe UI", 14F, FontStyle.Bold), Padding = new Padding(4, 0, 0, 0), AutoEllipsis = true };
            panel.Controls.Add(value);
            panel.Controls.Add(titleLabel);
            // Equal width columns that follow the window width.
            tiles.ColumnCount = tileValues.Count + 1;
            tiles.ColumnStyles.Add(new ColumnStyle(SizeType.Percent, 100F));
            tiles.Controls.Add(panel, tileValues.Count, 0);
            tileValues[key] = value;
        }

        private static DataGridView NewGrid()
        {
            return new DataGridView
            {
                Dock = DockStyle.Fill,
                ReadOnly = true,
                AllowUserToAddRows = false,
                AllowUserToDeleteRows = false,
                AllowUserToResizeRows = false,
                RowHeadersVisible = false,
                SelectionMode = DataGridViewSelectionMode.FullRowSelect,
                MultiSelect = false,
                AutoSizeColumnsMode = DataGridViewAutoSizeColumnsMode.None,
                BackgroundColor = Color.White,
                BorderStyle = BorderStyle.None
            };
        }

        private ContextMenuStrip GridMenu(DataGridView grid)
        {
            var menu = new ContextMenuStrip();
            menu.Items.Add("Copy link S3", null, (s, e) => CopyCell(grid, "Link S3"));
            menu.Items.Add("Copy tên file", null, (s, e) => CopyCell(grid, "File"));
            menu.Items.Add("Copy lỗi", null, (s, e) => CopyCell(grid, "Lỗi"));
            grid.CellMouseDown += (s, e) =>
            {
                if (e.Button == MouseButtons.Right && e.RowIndex >= 0)
                    grid.CurrentCell = grid.Rows[e.RowIndex].Cells[Math.Max(0, e.ColumnIndex)];
            };
            return menu;
        }

        private static void CopyCell(DataGridView grid, string column)
        {
            if (grid.CurrentRow == null || !grid.Columns.Contains(column)) return;
            string value = Convert.ToString(grid.CurrentRow.Cells[column].Value);
            if (!string.IsNullOrEmpty(value)) Clipboard.SetText(value);
        }

        private void ColorRows(object sender, DataGridViewCellFormattingEventArgs e)
        {
            var grid = (DataGridView)sender;
            if (e.RowIndex < 0 || !grid.Columns.Contains("Trạng thái")) return;
            string state = Convert.ToString(grid.Rows[e.RowIndex].Cells["Trạng thái"].Value);
            string error = grid.Columns.Contains("Lỗi") ? Convert.ToString(grid.Rows[e.RowIndex].Cells["Lỗi"].Value) : "";
            if (state == StatusText(SyncStatus.Failed)) e.CellStyle.BackColor = Color.FromArgb(253, 226, 226);
            else if (!string.IsNullOrEmpty(error)) e.CellStyle.BackColor = Color.FromArgb(255, 244, 214);
        }

        // ---------------------------------------------------------------- refresh

        private sealed class Snapshot
        {
            public RunnerState Runner;
            public MonitorSummary Summary;
            public List<MonitorImageRow> Rows;
            public string[] LogLines;
            public DateTime? LogWrittenAt;
            public string Error;
        }

        private void RefreshAll()
        {
            if (Interlocked.Exchange(ref busy, 1) == 1) return;
            TabPage tab = tabs.SelectedTab;
            string search = searchBox.Text;
            ThreadPool.QueueUserWorkItem(_ =>
            {
                var snap = new Snapshot();
                try
                {
                    snap.Runner = RunnerControl.Query();
                    string logPath = LogTail.PathFor(logFolder, DateTime.Now);
                    if (File.Exists(logPath)) snap.LogWrittenAt = File.GetLastWriteTime(logPath);
                    if (tab == logTab) snap.LogLines = LogTail.Read(logPath, 500);

                    snap.Summary = queries.Summary(DateTime.Now);
                    if (tab == imagesTab) snap.Rows = queries.RecentImages(ImageRows, search);
                    else if (tab == problemsTab) snap.Rows = queries.Problems(ImageRows);
                }
                catch (Exception ex)
                {
                    snap.Error = ex.Message;
                }

                try
                {
                    if (!IsDisposed) BeginInvoke((Action)(() => Apply(snap, tab)));
                    else Interlocked.Exchange(ref busy, 0);
                }
                catch (InvalidOperationException)
                {
                    Interlocked.Exchange(ref busy, 0);
                }
            });
        }

        private void Apply(Snapshot snap, TabPage tab)
        {
            try
            {
                if (snap.Runner != null) ShowRunner(snap.Runner, snap.LogWrittenAt);
                if (snap.Summary != null) ShowSummary(snap.Summary);
                if (snap.Rows != null) ShowRows(tab == problemsTab ? problemsGrid : imagesGrid, snap.Rows);
                if (snap.LogLines != null) ShowLog(snap.LogLines);
                footer.Text = (snap.Error == null ? "Cập nhật " : "LỖI ĐỌC DỮ LIỆU: " + snap.Error + "  |  thử lại ") +
                              DateTime.Now.ToString("HH:mm:ss", CultureInfo.InvariantCulture) +
                              "  |  DB: " + DatabaseName() + "  |  config: " + configPath;
                footer.ForeColor = snap.Error == null ? SystemColors.ControlText : Color.Firebrick;
            }
            finally
            {
                Interlocked.Exchange(ref busy, 0);
            }
        }

        private void ShowRunner(RunnerState runner, DateTime? logWrittenAt)
        {
            runnerKind = runner.Kind;
            TimeSpan? logAge = logWrittenAt.HasValue ? DateTime.Now - logWrittenAt.Value : (TimeSpan?)null;
            int staleSeconds = Math.Max(180, settings.Log.SummaryIntervalSeconds * 3);

            if (!runner.ProcessRunning)
            {
                stateLabel.Text = "● ĐÃ DỪNG";
                stateLabel.ForeColor = Color.Firebrick;
            }
            else if (logAge.HasValue && logAge.Value.TotalSeconds > staleSeconds)
            {
                stateLabel.Text = "● ĐANG CHẠY, nhưng log không cập nhật " + Age(logAge.Value);
                stateLabel.ForeColor = Color.DarkOrange;
            }
            else
            {
                stateLabel.Text = "● ĐANG CHẠY";
                stateLabel.ForeColor = Color.ForestGreen;
            }

            detailLabel.Text = runner.Detail + "   |   log: " +
                               (logAge.HasValue ? "ghi cách đây " + Age(logAge.Value) : "chưa có file log hôm nay") +
                               "   |   " + LogTail.PathFor(logFolder, DateTime.Now);
            startButton.Enabled = !runner.ProcessRunning && runner.Kind != RunnerKind.None;
            stopButton.Enabled = runner.ProcessRunning && runner.Kind != RunnerKind.None;
        }

        private void ShowSummary(MonitorSummary s)
        {
            tileValues["realtime"].Text = N(s.RealtimeWaiting);
            tileValues["backfill"].Text = N(s.BackfillWaiting) + (s.BackfillWaiting > 0 ? "  (" + SummaryReporter.Size(s.BackfillWaitingBytes) + ")" : "");
            tileValues["wss"].Text = N(s.WaitingForWss);
            tileValues["failed"].Text = N(s.FailedOnDisk);
            tileValues["failed"].ForeColor = s.FailedOnDisk > 0 ? Color.Firebrick : SystemColors.ControlText;
            tileValues["uploaded"].Text = N(s.UploadedToday) + "  (" + SummaryReporter.Size(s.UploadedTodayBytes) + ")";
            tileValues["matched"].Text = N(s.MatchedToday);
            tileValues["unmatched"].Text = N(s.UnmatchedToday) + " / " + N(s.CorruptToday);
            tileValues["sent"].Text = N(s.SentToWssToday) + (s.FailedToday > 0 ? "  (lỗi " + N(s.FailedToday) + ")" : "");
            tileValues["sent"].ForeColor = s.FailedToday > 0 ? Color.Firebrick : SystemColors.ControlText;
            tileValues["last"].Text = s.LastUploadAt.HasValue
                ? (s.LastUploadAt.Value.Date == DateTime.Today
                    ? s.LastUploadAt.Value.ToString("HH:mm:ss", CultureInfo.InvariantCulture)
                    : s.LastUploadAt.Value.ToString("dd/MM HH:mm", CultureInfo.InvariantCulture))
                : "–";
        }

        private void ShowRows(DataGridView grid, List<MonitorImageRow> rows)
        {
            long? selectedId = grid.CurrentRow != null && grid.Columns.Contains("Id") ? grid.CurrentRow.Cells["Id"].Value as long? : null;
            int firstRow = grid.FirstDisplayedScrollingRowIndex;

            var table = new DataTable();
            table.Columns.Add("Id", typeof(long));
            table.Columns.Add("Thiết bị", typeof(string));
            table.Columns.Add("Giờ chụp", typeof(string));
            table.Columns.Add("File", typeof(string));
            table.Columns.Add("Ghép", typeof(string));
            table.Columns.Add("TrackId", typeof(string));
            table.Columns.Add("Trạng thái", typeof(string));
            table.Columns.Add("Thử lại", typeof(int));
            table.Columns.Add("Upload", typeof(string));
            table.Columns.Add("Gửi WSS", typeof(string));
            table.Columns.Add("File local", typeof(string));
            table.Columns.Add("Link S3", typeof(string));
            table.Columns.Add("Lỗi", typeof(string));
            foreach (MonitorImageRow r in rows)
            {
                table.Rows.Add(r.Id, r.DeviceName, Time(r.CaptureTime, "dd/MM HH:mm:ss"), r.FileName, KindText(r.MatchKind),
                    r.TrackId.HasValue ? r.TrackId.Value.ToString(CultureInfo.InvariantCulture) : "",
                    StatusText(r.Status), r.RetryCount, Time(r.UploadedAt, "HH:mm:ss"), Time(r.WmsSentAt, "HH:mm:ss"),
                    r.DeletedAt.HasValue ? "đã xóa" : "còn", r.S3Url ?? "", r.LastError ?? "");
            }

            bool first = grid.DataSource == null;
            grid.DataSource = table;
            if (first)
            {
                int[] widths = { 70, 70, 110, 330, 90, 70, 130, 60, 70, 70, 70, 420, 400 };
                for (int i = 0; i < widths.Length && i < grid.Columns.Count; i++) grid.Columns[i].Width = widths[i];
            }

            if (selectedId.HasValue)
            {
                foreach (DataGridViewRow row in grid.Rows)
                {
                    if ((long)row.Cells["Id"].Value == selectedId.Value)
                    {
                        grid.CurrentCell = row.Cells[0];
                        break;
                    }
                }
            }
            else
            {
                grid.ClearSelection();
            }
            if (firstRow > 0 && firstRow < grid.Rows.Count) grid.FirstDisplayedScrollingRowIndex = firstRow;
        }

        private void ShowLog(string[] lines)
        {
            string text = string.Join(Environment.NewLine, lines);
            if (text == lastLogText) return;
            bool atEnd = logBox.SelectionStart >= logBox.TextLength - 2 || logBox.TextLength == 0;
            lastLogText = text;
            logBox.Text = text;
            if (atEnd)
            {
                logBox.SelectionStart = logBox.TextLength;
                logBox.ScrollToCaret();
            }
        }

        // ---------------------------------------------------------------- actions

        private void StartRunner()
        {
            string error = RunnerControl.Start(runnerKind);
            if (error != null) MessageBox.Show(this, error, "Không chạy được", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshAll();
        }

        private void StopRunner()
        {
            if (MessageBox.Show(this,
                    "Dừng xử lý ảnh?" + Environment.NewLine + Environment.NewLine +
                    "Task sẽ bị tắt (Disabled) để không tự chạy lại, kể cả khi khởi động lại máy." + Environment.NewLine +
                    "Ảnh chưa upload vẫn nằm trên ổ. Bấm Chạy để làm tiếp, không mất dữ liệu.",
                    "Dừng DwsImageSync", MessageBoxButtons.YesNo, MessageBoxIcon.Question, MessageBoxDefaultButton.Button2) != DialogResult.Yes)
                return;
            string error = RunnerControl.Stop(runnerKind);
            if (error != null) MessageBox.Show(this, error, "Không dừng được", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            RefreshAll();
        }

        private void RunCheck()
        {
            string exe = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "DwsImageSync.exe");
            if (!File.Exists(exe))
            {
                MessageBox.Show(this, "Không thấy " + exe, "Kiểm tra kết nối", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                return;
            }
            checkButton.Enabled = false;
            checkButton.Text = "Đang kiểm tra…";
            ThreadPool.QueueUserWorkItem(_ =>
            {
                string output, error;
                int code;
                try
                {
                    code = RunnerControl.Run(exe, "check --config \"" + configPath + "\"", out output, out error);
                }
                catch (Exception ex)
                {
                    code = -1;
                    output = "";
                    error = ex.Message;
                }
                BeginInvoke((Action)(() =>
                {
                    checkButton.Enabled = true;
                    checkButton.Text = "Kiểm tra kết nối";
                    ShowText("Kiểm tra kết nối: " + (code == 0 ? "OK" : "CÓ LỖI"), (output + Environment.NewLine + error).Trim());
                }));
            });
        }

        private void ShowText(string title, string text)
        {
            using (var dialog = new Form { Text = title, Width = 900, Height = 420, StartPosition = FormStartPosition.CenterParent, Font = Font })
            {
                var box = new TextBox
                {
                    Dock = DockStyle.Fill, Multiline = true, ReadOnly = true, ScrollBars = ScrollBars.Both, WordWrap = false,
                    Font = new Font("Consolas", 9F), Text = text.Replace("\n", Environment.NewLine).Replace("\r\r", "\r"),
                    BackColor = Color.White
                };
                dialog.Controls.Add(box);
                dialog.ShowDialog(this);
            }
        }

        private void OpenLogFolder()
        {
            try
            {
                Process.Start(new ProcessStartInfo("explorer.exe", "\"" + logFolder + "\"") { UseShellExecute = true });
            }
            catch (Exception ex)
            {
                MessageBox.Show(this, ex.Message, "Mở thư mục log", MessageBoxButtons.OK, MessageBoxIcon.Warning);
            }
        }

        protected override void OnFormClosed(FormClosedEventArgs e)
        {
            timer.Stop();
            timer.Dispose();
            base.OnFormClosed(e);
        }

        // ---------------------------------------------------------------- text helpers

        public static string StatusText(SyncStatus status)
        {
            switch (status)
            {
                case SyncStatus.New: return "Mới";
                case SyncStatus.ReadyToUpload: return "Chờ upload";
                case SyncStatus.Uploaded: return "Đã upload, chờ WSS";
                case SyncStatus.Done: return "Xong";
                case SyncStatus.Failed: return "LỖI";
                default: return status.ToString();
            }
        }

        public static string KindText(MatchKind kind)
        {
            switch (kind)
            {
                case MatchKind.Pending: return "Đang ghép";
                case MatchKind.Matched: return "Ghép được";
                case MatchKind.Unmatched: return "Không ghép";
                case MatchKind.Corrupt: return "Ảnh hỏng";
                default: return kind.ToString();
            }
        }

        private string DatabaseName()
        {
            try
            {
                var b = new System.Data.SqlClient.SqlConnectionStringBuilder(settings.ConnectionString);
                return b.InitialCatalog + " @ " + b.DataSource;
            }
            catch (ArgumentException)
            {
                return "?";
            }
        }

        private static string N(long value)
        {
            return value.ToString("#,0", CultureInfo.InvariantCulture);
        }

        private static string Time(DateTime? value, string format)
        {
            return value.HasValue ? value.Value.ToString(format, CultureInfo.InvariantCulture) : "";
        }

        private static string Age(TimeSpan age)
        {
            if (age.TotalSeconds < 90) return (int)Math.Max(0, age.TotalSeconds) + " giây";
            if (age.TotalMinutes < 90) return (int)age.TotalMinutes + " phút";
            return (int)age.TotalHours + " giờ";
        }
    }
}
