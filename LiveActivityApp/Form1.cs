using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.Media;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using System.Windows.Forms;

namespace LiveActivityApp
{
    public partial class Form1 : Form
    {
        // =========================
        // WinAPI & SendInput interop
        // =========================

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool SetForegroundWindow(IntPtr hWnd);

        [DllImport("user32.dll")]
        [return: MarshalAs(UnmanagedType.Bool)]
        static extern bool IsWindow(IntPtr hWnd);

        [DllImport("user32.dll", SetLastError = true)]
        private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

        private const int INPUT_KEYBOARD = 1;
        private const uint KEYEVENTF_KEYUP = 0x0002;
        private const uint KEYEVENTF_SCANCODE = 0x0008;
        private const uint KEYEVENTF_EXTENDEDKEY = 0x0001;
        private const ushort SC_ENTER = 0x1C;

        private const byte VK_CONTROL = 0x11;
        private const byte VK_SHIFT = 0x10;
        private const byte VK_MENU = 0x12; // ALT
        private const byte VK_TAB = 0x09;

        // ===== Focus/activation interop =====
        [DllImport("user32.dll")]
        static extern bool ShowWindowAsync(IntPtr hWnd, int nCmdShow);

        [DllImport("user32.dll")]
        static extern bool IsIconic(IntPtr hWnd);

        [DllImport("user32.dll")]
        static extern IntPtr GetForegroundWindow();

        [DllImport("user32.dll")]
        static extern uint GetWindowThreadProcessId(IntPtr hWnd, out uint lpdwProcessId);

        [DllImport("user32.dll")]
        static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);

        [DllImport("kernel32.dll")]
        static extern uint GetCurrentThreadId();

        [DllImport("user32.dll", SetLastError = true)]
        static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

        [DllImport("user32.dll")]
        static extern bool FlashWindowEx(ref FLASHWINFO pwfi);

        [DllImport("user32.dll")]
        static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

        [DllImport("user32.dll")]
        static extern bool IsWindowVisible(IntPtr hWnd);

        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

        [DllImport("user32.dll")]
        static extern int GetWindowTextLength(IntPtr hWnd);

        private const int SW_SHOW = 5;
        private const int SW_RESTORE = 9;

        private static readonly IntPtr HWND_TOPMOST = new IntPtr(-1);
        private static readonly IntPtr HWND_NOTOPMOST = new IntPtr(-2);
        private const uint SWP_NOSIZE = 0x0001;
        private const uint SWP_NOMOVE = 0x0002;
        private const uint SWP_NOACTIVATE = 0x0010;

        [StructLayout(LayoutKind.Sequential)]
        private struct FLASHWINFO
        {
            public uint cbSize;
            public IntPtr hwnd;
            public uint dwFlags;
            public uint uCount;
            public uint dwTimeout;
        }

        // --- Elevation helpers (place inside Form1, not in LowLevelInputSuppressor) ---
        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool OpenProcessToken(IntPtr ProcessHandle, uint DesiredAccess, out IntPtr TokenHandle);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern IntPtr OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);

        [DllImport("advapi32.dll", SetLastError = true)]
        static extern bool GetTokenInformation(IntPtr TokenHandle, int TokenInformationClass, IntPtr TokenInformation, int TokenInformationLength, out int ReturnLength);

        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool CloseHandle(IntPtr hObject);

        const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
        const uint TOKEN_QUERY = 0x0008;
        const int TokenElevation = 20;

        // Simple logging helper
        private void Log(string msg)
        {
            try { Debug.WriteLine($"[LiveActivityApp] {msg}"); } catch { }
            lblStatus.Text = $"Status: {msg}";
        }

        // Send a key by virtual key code
        private bool TypeTextSmart(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;

            // 1) Try Unicode SendInput (best for arbitrary chars)
            var inputs = new List<INPUT>(text.Length * 2);
            foreach (var ch in text)
            {
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = (ushort)ch,
                            dwFlags = KEYEVENTF_UNICODE,
                            time = 0,
                            dwExtraInfo = IntPtr.Zero
                        }
                    }
                });
                inputs.Add(new INPUT
                {
                    type = INPUT_KEYBOARD,
                    U = new InputUnion
                    {
                        ki = new KEYBDINPUT
                        {
                            wVk = 0,
                            wScan = (ushort)ch,
                            dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP,
                            time = 0,
                            dwExtraInfo = IntPtr.Zero
                        }
                    }
                });
            }

            var sent = SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf(typeof(INPUT)));
            if (sent == inputs.Count) return true;
            
            // CRITICAL FIX: If ANY characters were sent (sent > 0), don't try fallbacks
            // This prevents duplicate input from multiple methods
            if (sent > 0)
            {
                var errCode = Marshal.GetLastWin32Error();
                Log($"SendInput partially failed ({sent}/{inputs.Count}) err={errCode}. Not trying fallbacks to avoid duplicates.");
                return false; // Partial success - don't duplicate with fallbacks
            }
            
            var errCode2 = Marshal.GetLastWin32Error();
            Log($"SendInput completely failed ({sent}/{inputs.Count}) err={errCode2}. Trying fallbacks.");

            // 2) Fallback: SendKeys with special characters escaped
            // Only try if NO characters were sent to avoid duplicates
            try
            {
                SendKeys.SendWait(EscapeSendKeys(text));
                return true;
            }
            catch (Exception ex)
            {
                Log($"SendKeys fallback failed: {ex.Message}");
            }

            // 3) Clipboard paste fallback (preserves original clipboard if possible)
            if (TryClipboardPasteFallback(text)) return true;

            return false;
        }

        private bool TryClipboardPasteFallback(string text)
        {
            if (string.IsNullOrEmpty(text)) return true;

            IDataObject? backupData = null;
            bool hadClipboard = false;

            try
            {
                backupData = Clipboard.GetDataObject();
                hadClipboard = backupData != null;
            }
            catch { /* unable to read clipboard; continue */ }

            try
            {
                Clipboard.SetText(text, TextDataFormat.UnicodeText);
                PressCombo(VK_CONTROL, VkFromLetter('V'));
                return true;
            }
            catch (Exception ex)
            {
                Log($"Clipboard fallback failed: {ex.Message}");
                return false;
            }
            finally
            {
                if (hadClipboard && backupData != null)
                {
                    try { Clipboard.SetDataObject(backupData, true); }
                    catch { /* best effort restore */ }
                }
            }
        }

        // Check if the process owning the given window handle is elevated
        private static bool IsProcessElevatedByHwnd(IntPtr hWnd)
        {
            GetWindowThreadProcessId(hWnd, out uint pid);
            if (pid == 0) return false;

            IntPtr hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
            if (hProc == IntPtr.Zero) return false;

            try
            {
                if (!OpenProcessToken(hProc, TOKEN_QUERY, out var hTok) || hTok == IntPtr.Zero) return false;
                try
                {
                    int size;
                    GetTokenInformation(hTok, TokenElevation, IntPtr.Zero, 0, out size);
                    IntPtr buf = Marshal.AllocHGlobal(size);
                    try
                    {
                        if (!GetTokenInformation(hTok, TokenElevation, buf, size, out _)) return false;
                        int elevated = Marshal.ReadInt32(buf);
                        return elevated != 0;
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                finally { CloseHandle(hTok); }
            }
            finally { CloseHandle(hProc); }
        }

        // Check if THIS process is elevated
        private static bool ThisProcessIsElevated()
        {
            using (var p = Process.GetCurrentProcess())
            {
                if (!OpenProcessToken(p.Handle, TOKEN_QUERY, out var hTok) || hTok == IntPtr.Zero) return false;
                try
                {
                    int size;
                    GetTokenInformation(hTok, TokenElevation, IntPtr.Zero, 0, out size);
                    IntPtr buf = Marshal.AllocHGlobal(size);
                    try
                    {
                        if (!GetTokenInformation(hTok, TokenElevation, buf, size, out _)) return false;
                        int elevated = Marshal.ReadInt32(buf);
                        return elevated != 0;
                    }
                    finally { Marshal.FreeHGlobal(buf); }
                }
                finally { CloseHandle(hTok); }
            }
        }

        // --- SendInput helpers ---
        private const uint FLASHW_TRAY = 0x00000002;
        private const uint FLASHW_TIMERNOFG = 0x0000000C;


        // =========================
        // App state
        // =========================

        private readonly System.Windows.Forms.Timer _masterTimer = new System.Windows.Forms.Timer();
        private bool _isSchedulerRunning = false;
        private bool _isExecutingSchedule = false;

        // Tray-related fields
        private NotifyIcon? _trayIcon;
        private ContextMenuStrip? _trayMenu;
        private bool _exiting = false;

        private readonly object _scheduleLock = new object();

        public Form1()
        {
            InitializeComponent();
            SetupApplication();
            this.FormClosed += (_, __) => _trayIcon?.Dispose();
            if (!IsDisposed && _trayIcon != null) RebuildTrayMenu();
        }

        /// <summary>
        /// Handles double-clicking a schedule entry to edit it.
        /// Now allows editing even while scheduler is running (but warns user).
        /// </summary>
        private void lvSchedule_DoubleClick(object? sender, EventArgs e)
        {
            // IMPROVED: Allow editing while running, but show warning
            if (_isSchedulerRunning)
            {
                var result = MessageBox.Show(
                    "The scheduler is currently running. Editing this entry may cause unexpected behavior.\n\nDo you want to continue?",
                    "Warning",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (result != DialogResult.Yes) return;
            }

            if (lvSchedule.SelectedItems.Count == 0) return;

            var item = lvSchedule.SelectedItems[0];
            if (item.Tag is not ScheduleEntry entry) return;

            // Build a stable snapshot of current window candidates
            var windows = new List<WindowInfo>();
            foreach (var it in cmbWindowTitles.Items)
                if (it is WindowInfo w) windows.Add(w);

            using var dlg = new EditScheduleForm(entry, BuildAllowedTokens(), windows);
            if (dlg.ShowDialog(this) == DialogResult.OK)
            {
                // Thread-safe update to the entry
                lock (_scheduleLock)
                {
                    // Reflect changes back to the ListView row
                    item.Text = entry.ScheduledTime.ToString("yyyy-MM-dd HH:mm:ss");
                    if (item.SubItems.Count > 1) item.SubItems[1].Text = entry.Message;
                    if (item.SubItems.Count > 2) item.SubItems[2].Text = entry.TargetWindow?.Title ?? "";
                    if (item.SubItems.Count > 3) item.SubItems[3].Text = FormatActionsLog(entry.Actions, entry.ActionDelaySeconds);
                    lvSchedule.Refresh();
                }
                lblStatus.Text = "Status: Schedule updated.";
            }
        }

        // Tray mode helpers

        private const uint KEYEVENTF_UNICODE = 0x0004;
        private bool IsTrayMode => chkTrayMode?.Checked == true;

        private void UpdateTrayModeUI()
        {
            if (chkTrayMode == null) return;

            if (chkTrayMode.Checked)
            {
                chkTrayMode.Text = "ON";
                chkTrayMode.BackColor = Color.SeaGreen;
                chkTrayMode.ForeColor = Color.White;
            }
            else
            {
                chkTrayMode.Text = "OFF";
                chkTrayMode.BackColor = Color.Firebrick;
                chkTrayMode.ForeColor = Color.White;

                // When tray mode is OFF, make sure the icon doesn't linger
                if (_trayIcon != null) _trayIcon.Visible = false;
            }
        }

        private void SetupApplication()
        {
            // master timer
            _masterTimer.Interval = 1000;
            _masterTimer.Tick += MasterTimer_Tick;
            _masterTimer.Start();

            // button wiring
            btnRefresh.Click += btnRefresh_Click;
            lvSchedule.DoubleClick += lvSchedule_DoubleClick;
            btnAddSchedule.Click += btnAddSchedule_Click;
            btnDeleteSchedule.Click += btnDeleteSchedule_Click;
            btnAddAlarm.Click += btnAddAlarm_Click;
            btnDeleteAlarm.Click += btnDeleteAlarm_Click;

            // action dropdowns with static token list including "NONE"
            var tokens = BuildAllowedTokens();

            cbAction.DropDownStyle = ComboBoxStyle.DropDownList;
            cbAction.Items.Clear();
            cbAction.Items.AddRange(tokens.ToArray());
            if (cbAction.SelectedIndex < 0) cbAction.SelectedIndex = 0;

            cbAction2.DropDownStyle = ComboBoxStyle.DropDownList;
            cbAction2.Items.Clear();
            cbAction2.Items.AddRange(tokens.ToArray());
            if (cbAction2.SelectedIndex < 0) cbAction2.SelectedIndex = 0;

            // Prefer the embedded application icon for form + tray
            try
            {
                var exeIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath);
                if (exeIcon != null) Icon = exeIcon;
            }
            catch { /* keep designer/default icon */ }

            // tray icon setup
            SetupTray();
            this.Resize += Form1_Resize;
            this.FormClosing += Form1_FormClosing;

            // delay dropdown (0.5..5.0 step 0.5)
            cbActionDelay.DropDownStyle = ComboBoxStyle.DropDownList;
            if (cbActionDelay.Items.Count == 0)
            {
                for (double s = 0.5; s <= 5.0 + 1e-6; s += 0.5)
                    cbActionDelay.Items.Add(s.ToString("0.##", CultureInfo.InvariantCulture));
            }
            if (cbActionDelay.SelectedIndex < 0) cbActionDelay.SelectedIndex = 1;

            // tray mode checkbox (CheckedChanged wired in Designer)
            chkTrayMode.Checked = true;
            UpdateTrayModeUI();

            // initial UI
            this.Text = "Alarm and Auto Tool";
            btnStop.Enabled = false;
            lblStatus.Text = "Status: Idle.";
            txtScheduleMessage.Text = "Type your message here";
            txtAlarmMessage.Text = "Type Alarm message here";

            PopulateRunningApps();
            FitListViewColumns();
        }

        // =========================================================================
        // Master tick - runs every second to check schedules and update alarms
        // =========================================================================
        private void MasterTimer_Tick(object? sender, EventArgs e)
        {
            UpdateAlarmsDisplay();
            if (_isSchedulerRunning) _ = RunSchedulerCheckAsync();
        }

        // =========================
        // SCHEDULER
        // =========================

        /// <summary>
        /// Executes any schedule entries that are due (ScheduledTime &lt;= now).
        /// Overdue items run on the next tick instead of being stuck forever.
        /// Uses async delays so the UI timer keeps ticking.
        /// </summary>
        private async Task RunSchedulerCheckAsync()
        {
            if (_isExecutingSchedule) return;
            _isExecutingSchedule = true;

            try
            {
                var now = DateTime.Now;
                var toProcess = new List<(ListViewItem Item, ScheduleEntry Entry)>();

                lock (_scheduleLock)
                {
                    foreach (ListViewItem it in lvSchedule.Items)
                    {
                        if (it?.Tag is not ScheduleEntry entry) continue;
                        if (entry.HasExecuted) continue;
                        if (now >= entry.ScheduledTime)
                            toProcess.Add((it, entry));
                    }
                }

                var toRemove = new List<ListViewItem>();

                foreach (var (item, entry) in toProcess)
                {
                    entry.HasExecuted = true;

                    if (!IsWindow(entry.TargetWindow.Handle) && ResolveHandle(entry) == IntPtr.Zero)
                    {
                        lblStatus.Text = $"Status: SKIPPED '{entry.Message}' - window closed.";
                        toRemove.Add(item);
                        continue;
                    }

                    await ExecuteScheduledActionAsync(entry);
                    toRemove.Add(item);
                }

                if (toRemove.Count > 0)
                {
                    lock (_scheduleLock)
                    {
                        lvSchedule.BeginUpdate();
                        try
                        {
                            foreach (var item in toRemove)
                            {
                                if (item.ListView == lvSchedule)
                                    lvSchedule.Items.Remove(item);
                            }
                        }
                        finally
                        {
                            lvSchedule.EndUpdate();
                        }
                    }
                }

                if (_isSchedulerRunning && lvSchedule.Items.Count == 0)
                {
                    btnStop_Click(this, EventArgs.Empty);
                    lblStatus.Text = "Status: All scheduled tasks complete. Scheduler stopped.";
                    RebuildTrayMenu();
                }
            }
            finally
            {
                _isExecutingSchedule = false;
            }
        }

        /// <summary>
        /// Adds a new schedule entry to the list.
        /// IMPROVED: Better validation and clearer error messages.
        /// Now allows adding even while scheduler is running.
        /// </summary>
        private void btnAddSchedule_Click(object sender, EventArgs e)
        {
            // VALIDATION: Check for required inputs
            if (cmbWindowTitles.SelectedIndex < 0)
            {
                MessageBox.Show(
                    "Please select a target window from the dropdown.\n\nClick 'Refresh List' to update available windows.",
                    "No Window Selected",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                lblStatus.Text = "Status: Select a window first.";
                return;
            }

            if (string.IsNullOrWhiteSpace(txtScheduleMessage.Text))
            {
                MessageBox.Show(
                    "Please enter a message to send.\n\nThe message box cannot be empty.",
                    "No Message Entered",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                lblStatus.Text = "Status: Enter a message first.";
                return;
            }

            // VALIDATION: Check if scheduled time is in the past
            var scheduleAt = GetScheduleDateTime();
            if (scheduleAt < DateTime.Now)
            {
                var result = MessageBox.Show(
                    $"The scheduled time ({scheduleAt:g}) is in the past.\n\nDo you want to add it anyway?",
                    "Past Schedule Time",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);

                if (result != DialogResult.Yes) return;
            }

            var selectedWindow = (WindowInfo)cmbWindowTitles.Items[cmbWindowTitles.SelectedIndex];

            // VALIDATION: Check if window still exists
            if (!IsWindow(selectedWindow.Handle))
            {
                var result = MessageBox.Show(
                    $"The selected window '{selectedWindow.Title}' appears to be closed.\n\nDo you want to add it to the schedule anyway?",
                    "Window May Be Closed",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (result != DialogResult.Yes)
                {
                    lblStatus.Text = "Status: Window closed. Refresh the list or select another window.";
                    return;
                }
            }

            // Build actions from BOTH dropdowns, ignoring "NONE"
            var actions = new List<string>();
            AddActionIfValid(actions, cbAction);
            AddActionIfValid(actions, cbAction2);

            double delaySec = GetSelectedDelaySeconds();

            var newEntry = new ScheduleEntry(scheduleAt, txtScheduleMessage.Text, selectedWindow, actions)
            {
                ActionDelaySeconds = delaySec
            };

            // Create the row outside the lock first
            var row = new ListViewItem(newEntry.ScheduledTime.ToString("yyyy-MM-dd HH:mm:ss"));
            row.SubItems.Add(newEntry.Message);
            row.SubItems.Add(newEntry.TargetWindow.Title);
            row.SubItems.Add(FormatActionsLog(newEntry.Actions, newEntry.ActionDelaySeconds));
            row.Tag = newEntry;

            // Use Invoke to ensure thread-safe UI update
            if (lvSchedule.InvokeRequired)
            {
                lvSchedule.Invoke((MethodInvoker)(() =>
                {
                    lock (_scheduleLock)
                    {
                        lvSchedule.Items.Add(row);
                    }
                }));
            }
            else
            {
                lock (_scheduleLock)
                {
                    lvSchedule.Items.Add(row);
                }
            }

            lblStatus.Text = $"Status: Added schedule for {newEntry.ScheduledTime:g}.";

            // IMPROVED: Clear the message box for next entry (optional convenience)
            // Uncomment if you want this behavior:
            // txtScheduleMessage.Clear();
        }

        /// <summary>
        /// Focuses the target window, types the message, then runs selected actions.
        /// Delays use await so the UI message pump keeps running.
        /// </summary>
        private async Task ExecuteScheduledActionAsync(ScheduleEntry entry)
        {
            if (entry?.TargetWindow == null)
            {
                lblStatus.Text = "Status: SKIPPED. No target window.";
                return;
            }

            var hWnd = ResolveHandle(entry);
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd))
            {
                Log($"SKIPPED. Window '{entry.TargetWindow?.Title}' not found.");
                return;
            }

            bool targetElevated = IsProcessElevatedByHwnd(hWnd);
            bool meElevated = ThisProcessIsElevated();
            if (targetElevated && !meElevated)
            {
                Log("SKIPPED. Target app is Admin. Run this app as Admin to type into it.");
                return;
            }

            if (!await BringToFrontReliableAsync(hWnd))
            {
                Log("Could not bring target to foreground.");
                return;
            }

            await Task.Delay(150);

            if (!TypeTextSmart(entry.Message))
            {
                Log("Typing failed (SendInput & SendKeys).");
                return;
            }

            // Settle so typing finishes before actions; action delay is only between actions
            await Task.Delay(250);

            if (entry.Actions?.Count > 0)
                await ExecuteActionsAsync(entry.Actions, entry.ActionDelaySeconds);

            lblStatus.Text = (entry.Actions != null && entry.Actions.Count > 0)
                ? $"Status: EXECUTED '{entry.Message}' + {entry.Actions.Count} action(s) at {DateTime.Now:T}."
                : $"Status: Typed message only at {DateTime.Now:T}.";
        }

        // =========================
        // ALARMS
        // =========================

        /// <summary>
        /// Updates alarm countdowns and fires a one-shot alert when an alarm becomes due.
        /// </summary>
        private void UpdateAlarmsDisplay()
        {
            foreach (ListViewItem item in lvAlarms.Items)
            {
                if (item.Tag is not AlarmEntry entry) continue;

                TimeSpan remaining = entry.AlarmTime - DateTime.Now;

                if (remaining.TotalSeconds > 0)
                {
                    item.SubItems[1].Text = remaining.ToString(@"d\.hh\:mm\:ss");
                    item.BackColor = remaining.TotalSeconds < 10 ? Color.LightCoral : SystemColors.Window;
                }
                else
                {
                    item.SubItems[1].Text = "Finished";
                    item.BackColor = Color.LightGray;

                    if (!entry.HasAlerted)
                    {
                        entry.HasAlerted = true;
                        FireAlarmAlert(entry);
                    }
                }
            }
        }

        private void FireAlarmAlert(AlarmEntry entry)
        {
            try { SystemSounds.Exclamation.Play(); } catch { /* ignore */ }

            if (_trayIcon != null && (IsTrayMode || _trayIcon.Visible))
            {
                try
                {
                    _trayIcon.Visible = true;
                    _trayIcon.ShowBalloonTip(5000, "Alarm", entry.Message, ToolTipIcon.Info);
                }
                catch { /* ignore */ }
            }

            if (Visible && WindowState != FormWindowState.Minimized)
            {
                MessageBox.Show(this, entry.Message, "Alarm", MessageBoxButtons.OK, MessageBoxIcon.Information);
            }

            lblStatus.Text = $"Status: Alarm — {entry.Message}";
        }

        private void btnAddAlarm_Click(object sender, EventArgs e)
        {
            // VALIDATION: Check for alarm message
            if (string.IsNullOrWhiteSpace(txtAlarmMessage.Text))
            {
                MessageBox.Show(
                    "Please enter a message for the alarm.",
                    "No Alarm Message",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Warning);
                lblStatus.Text = "Status: Please enter an alarm message.";
                return;
            }

            // VALIDATION: Check if alarm time is in the past
            var alarmAt = GetAlarmDateTime();
            if (alarmAt < DateTime.Now)
            {
                var result = MessageBox.Show(
                    $"The alarm time ({alarmAt:g}) is in the past.\n\nDo you want to add it anyway?",
                    "Past Alarm Time",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);

                if (result != DialogResult.Yes) return;
            }

            var newEntry = new AlarmEntry(alarmAt, txtAlarmMessage.Text);

            var alarmItem = new ListViewItem(newEntry.Message);
            alarmItem.SubItems.Add("Calculating...");
            alarmItem.Tag = newEntry;

            lvAlarms.Items.Add(alarmItem);
            lblStatus.Text = $"Status: Added alarm for {newEntry.AlarmTime:g}.";
        }

        private DateTime GetScheduleDateTime() =>
            dtpScheduleDate.Value.Date + dtpScheduleTime.Value.TimeOfDay;

        private DateTime GetAlarmDateTime() =>
            dtpAlarmDate.Value.Date + dtpAlarmTime.Value.TimeOfDay;

        private void btnDeleteAlarm_Click(object sender, EventArgs e)
        {
            if (lvAlarms.SelectedItems.Count == 0)
            {
                lblStatus.Text = "Status: Select an alarm from the list to delete.";
                return;
            }

            foreach (ListViewItem it in lvAlarms.SelectedItems)
                lvAlarms.Items.Remove(it);

            lblStatus.Text = "Status: Selected alarm(s) deleted.";
        }

        // =========================
        // General UI helpers
        // =========================

        private void SetupTray()
        {
            _trayIcon = new NotifyIcon
            {
                Icon = this.Icon ?? SystemIcons.Application,
                Text = "Alarm and Auto Tool",
                Visible = false
            };

            _trayMenu = new ContextMenuStrip();
            _trayIcon.ContextMenuStrip = _trayMenu;
            _trayIcon.DoubleClick += (_, __) => RestoreFromTray();

            RebuildTrayMenu();
        }

        private void RebuildTrayMenu()
        {
            _trayMenu.Items.Clear();

            var miShow = new ToolStripMenuItem("Show", null, (_, __) => RestoreFromTray());
            var miStartStop = new ToolStripMenuItem(_isSchedulerRunning ? "Stop" : "Start", null, (_, __) =>
            {
                if (_isSchedulerRunning) btnStop_Click(this, EventArgs.Empty);
                else btnStart_Click(this, EventArgs.Empty);
                RebuildTrayMenu();
            });
            var miExit = new ToolStripMenuItem("Exit", null, (_, __) =>
            {
                _exiting = true;
                if (_trayIcon != null) { _trayIcon.Visible = false; _trayIcon.Dispose(); }
                Close();
            });

            _trayMenu.Items.Add(miShow);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(miStartStop);
            _trayMenu.Items.Add(new ToolStripSeparator());
            _trayMenu.Items.Add(miExit);
        }

        private void Form1_Resize(object? sender, EventArgs e)
        {
            if (IsTrayMode && WindowState == FormWindowState.Minimized)
                HideToTray();

            FitListViewColumns();
        }

        /// <summary>
        /// Keeps list columns readable as the form is resized.
        /// </summary>
        private void FitListViewColumns()
        {
            FitColumns(lvAlarms, 0.55f, 0.45f);
            FitColumns(lvSchedule, 0.28f, 0.28f, 0.24f, 0.20f);
        }

        private static void FitColumns(ListView list, params float[] weights)
        {
            if (list == null || list.Columns.Count == 0 || weights.Length == 0) return;

            int available = list.ClientSize.Width - SystemInformation.VerticalScrollBarWidth;
            if (available < 80) return;

            int count = Math.Min(list.Columns.Count, weights.Length);
            float total = 0f;
            for (int i = 0; i < count; i++) total += weights[i];
            if (total <= 0f) return;

            int used = 0;
            for (int i = 0; i < count; i++)
            {
                int w = (i == count - 1)
                    ? Math.Max(40, available - used)
                    : Math.Max(40, (int)(available * (weights[i] / total)));
                list.Columns[i].Width = w;
                used += w;
            }
        }

        private void Form1_FormClosing(object? sender, FormClosingEventArgs e)
        {
            if (IsTrayMode && !_exiting)
            {
                e.Cancel = true;
                HideToTray();
            }
        }

        private void HideToTray()
        {
            if (_trayIcon != null) _trayIcon.Visible = true;
            ShowInTaskbar = false;
            Hide();
        }

        private void RestoreFromTray()
        {
            Show();
            ShowInTaskbar = true;
            WindowState = FormWindowState.Normal;
            Activate();
            if (_trayIcon != null) _trayIcon.Visible = false;
        }

        //ACTION BUTTONS
        private void btnRefresh_Click(object sender, EventArgs e)
        {
            PopulateRunningApps();
            lblStatus.Text = "Status: Window list has been refreshed.";
        }

        /// <summary>
        /// Deletes selected schedule entries.
        /// IMPROVED: Now allows deletion even while scheduler is running (with warning).
        /// </summary>
        private void btnDeleteSchedule_Click(object sender, EventArgs e)
        {
            if (lvSchedule.SelectedItems.Count == 0)
            {
                lblStatus.Text = "Status: Select a schedule entry to delete.";
                return;
            }

            // IMPROVED: Warn if deleting while scheduler is running
            if (_isSchedulerRunning)
            {
                var result = MessageBox.Show(
                    "The scheduler is currently running.\n\nAre you sure you want to delete the selected entry?",
                    "Confirm Deletion",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Question);

                if (result != DialogResult.Yes) return;
            }

            // Thread-safe deletion
            lock (_scheduleLock)
            {
                foreach (ListViewItem it in lvSchedule.SelectedItems)
                    lvSchedule.Items.Remove(it);
            }

            lblStatus.Text = "Status: Selected schedule(s) deleted.";
        }

        /// <summary>
        /// Starts the scheduler.
        /// IMPROVED: Better validation before starting.
        /// </summary>
        private void btnStart_Click(object sender, EventArgs e)
        {
            if (lvSchedule.Items.Count == 0)
            {
                MessageBox.Show(
                    "The schedule is empty.\n\nAdd at least one scheduled task before starting the scheduler.",
                    "Cannot Start",
                    MessageBoxButtons.OK,
                    MessageBoxIcon.Information);
                lblStatus.Text = "Status: Cannot start. The schedule is empty.";
                return;
            }

            // VALIDATION: Check if any scheduled tasks have valid windows
            bool hasValidWindow = false;
            lock (_scheduleLock)
            {
                foreach (ListViewItem item in lvSchedule.Items)
                {
                    if (item.Tag is ScheduleEntry entry && IsWindow(entry.TargetWindow.Handle))
                    {
                        hasValidWindow = true;
                        break;
                    }
                }
            }

            if (!hasValidWindow)
            {
                var result = MessageBox.Show(
                    "Warning: None of the target windows in your schedule appear to be open.\n\nDo you want to start the scheduler anyway?",
                    "No Valid Windows",
                    MessageBoxButtons.YesNo,
                    MessageBoxIcon.Warning);

                if (result != DialogResult.Yes) return;
            }

            _isSchedulerRunning = true;
            LockSchedulerUI(true);
            Text = "Alarm and Auto Tool - RUNNING";
            lblStatus.Text = "Status: Scheduler is running...";
            RebuildTrayMenu();
        }

        private void btnStop_Click(object sender, EventArgs e)
        {
            _isSchedulerRunning = false;
            LockSchedulerUI(false);
            Text = "Alarm and Auto Tool - STOPPED";
            lblStatus.Text = "Status: Scheduler stopped.";
            RebuildTrayMenu();
        }

        /// <summary>
        /// Populates the window list with all currently running applications that have a visible window.
        /// </summary>
        private void PopulateRunningApps()
        {
            cmbWindowTitles.Items.Clear();

            try
            {
                foreach (Process p in Process.GetProcesses())
                {
                    using (p)
                    {
                        if (p.MainWindowHandle != IntPtr.Zero && !string.IsNullOrEmpty(p.MainWindowTitle))
                        {
                            cmbWindowTitles.Items.Add(new WindowInfo
                            {
                                Title = p.MainWindowTitle,
                                Handle = p.MainWindowHandle,
                                ProcessId = (uint)p.Id
                            });
                        }
                    }
                }
            }
            catch (Exception ex)
            {
                lblStatus.Text = $"Status: Error refreshing windows: {ex.Message}";
            }

            if (cmbWindowTitles.Items.Count > 0)
                cmbWindowTitles.SelectedIndex = 0;
            else
                lblStatus.Text = "Status: No windows found. Make sure applications are running.";
        }

        private void LockSchedulerUI(bool isRunning)
        {
            btnStart.Enabled = !isRunning;
            btnStop.Enabled = isRunning;
        }

        // ============================================
        // lvSchedule-as-editor helpers
        // ============================================

        private static List<string> BuildAllowedTokens()
        {
            // "NONE" first so it's the default / safe state
            var list = new List<string> { "NONE", "ENTER", "CTRL+ENTER", "TAB", "ALT+TAB" };
            for (char c = 'A'; c <= 'Z'; c++)
            {
                list.Add($"SHIFT+{c}");
                list.Add($"CTRL+{c}");
                list.Add($"ALT+{c}");
            }
            return list;
        }

        private static string FormatActionsLog(List<string> actions, double delaySec)
        {
            if (actions == null || actions.Count == 0) return "—";
            var delay = delaySec <= 0
                ? ""
                : $" @ {delaySec.ToString("0.##", CultureInfo.InvariantCulture)}s between";
            return string.Join(" | ", actions) + delay;
        }

        private double GetSelectedDelaySeconds()
        {
            if (cbActionDelay.SelectedItem is string s &&
                double.TryParse(s.Replace("s", "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out var val))
                return Math.Max(0.0, Math.Min(5.0, val));
            return 1.0;
        }

        private static void AddActionIfValid(List<string> actions, ComboBox cb)
        {
            var token = cb.SelectedItem as string;
            if (string.IsNullOrWhiteSpace(token)) return;
            if (token.Equals("NONE", StringComparison.OrdinalIgnoreCase)) return;
            if (actions.Exists(a => a.Equals(token, StringComparison.OrdinalIgnoreCase))) return;
            actions.Add(token);
        }

        // ============================================
        // SendInput helpers & interop types
        // ============================================

        // === Replaced helpers: now return bool so we can detect failure/fallbacks ===

        // Scan-code sender (returns whether the single event was injected)
        private static bool SendKeyScan(ushort scanCode, bool keyUp, bool extended = false)
        {
            var input = new INPUT[1];
            input[0].type = INPUT_KEYBOARD;
            input[0].U.ki.wVk = 0;
            input[0].U.ki.wScan = scanCode;
            input[0].U.ki.dwFlags = KEYEVENTF_SCANCODE
                                   | (keyUp ? KEYEVENTF_KEYUP : 0)
                                   | (extended ? KEYEVENTF_EXTENDEDKEY : 0);
            input[0].U.ki.time = 0;
            input[0].U.ki.dwExtraInfo = IntPtr.Zero;

            var sent = SendInput(1, input, Marshal.SizeOf(typeof(INPUT)));
            return sent == 1;
        }

        // VK sender (returns whether the single event was injected)
        private static bool SendKeyVK(byte vk, bool keyUp)
        {
            var input = new INPUT[1];
            input[0].type = INPUT_KEYBOARD;
            input[0].U.ki.wVk = vk;
            input[0].U.ki.wScan = 0;
            input[0].U.ki.dwFlags = keyUp ? KEYEVENTF_KEYUP : 0;
            input[0].U.ki.time = 0;
            input[0].U.ki.dwExtraInfo = IntPtr.Zero;

            var sent = SendInput(1, input, Marshal.SizeOf(typeof(INPUT)));
            return sent == 1;
        }

        // Unicode character sender (returns whether both events were injected)
        private static bool SendUnicodeChar(ushort ch)
        {
            var inputs = new INPUT[2];

            inputs[0].type = INPUT_KEYBOARD;
            inputs[0].U.ki.wVk = 0;
            inputs[0].U.ki.wScan = ch;
            inputs[0].U.ki.dwFlags = KEYEVENTF_UNICODE;
            inputs[0].U.ki.time = 0;
            inputs[0].U.ki.dwExtraInfo = IntPtr.Zero;

            inputs[1].type = INPUT_KEYBOARD;
            inputs[1].U.ki.wVk = 0;
            inputs[1].U.ki.wScan = ch;
            inputs[1].U.ki.dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP;
            inputs[1].U.ki.time = 0;
            inputs[1].U.ki.dwExtraInfo = IntPtr.Zero;

            var sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf(typeof(INPUT)));
            return sent == inputs.Length;
        }

        // Make the robust Enter try multiple paths in order.
        // Each method must complete fully (down + up) before trying the next.
        private static bool PressEnter_Robust()
        {
            bool down1 = SendKeyScan(SC_ENTER, false, false);
            if (down1)
            {
                bool up1 = SendKeyScan(SC_ENTER, true, false);
                if (up1) return true;
            }

            bool down2 = SendKeyVK(VK_RETURN, false);
            if (down2)
            {
                bool up2 = SendKeyVK(VK_RETURN, true);
                if (up2) return true;
            }

            bool down3 = SendKeyScan(SC_ENTER, false, true);
            if (down3)
            {
                bool up3 = SendKeyScan(SC_ENTER, true, true);
                if (up3) return true;
            }

            if (SendUnicodeChar(0x000D))
                return true;

            try
            {
                SendKeys.SendWait("{ENTER}");
                return true;
            }
            catch
            {
                return false;
            }
        }

        private static string EscapeSendKeys(string text)
        {
            if (string.IsNullOrEmpty(text)) return text;
            var sb = new StringBuilder(text.Length * 2);
            foreach (char c in text)
            {
                switch (c)
                {
                    case '+':
                    case '^':
                    case '%':
                    case '~':
                    case '(':
                    case ')':
                    case '{':
                    case '}':
                    case '[':
                    case ']':
                        sb.Append('{').Append(c).Append('}');
                        break;
                    default:
                        sb.Append(c);
                        break;
                }
            }
            return sb.ToString();
        }

        private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

        private static string GetWindowTitleSafe(IntPtr hWnd)
        {
            try
            {
                var length = GetWindowTextLength(hWnd);
                if (length <= 0) return string.Empty;
                var sb = new StringBuilder(length + 1);
                GetWindowText(hWnd, sb, sb.Capacity);
                return sb.ToString();
            }
            catch
            {
                return string.Empty;
            }
        }

        private static string SimplifyTitle(string title)
        {
            if (string.IsNullOrWhiteSpace(title)) return string.Empty;
            var simplified = Regex.Replace(title.Trim().ToLowerInvariant(), @"\s+", " ");
            simplified = Regex.Replace(simplified, @"[^a-z0-9 ]", string.Empty);
            return simplified;
        }

        private static bool TitleMatches(string original, string candidate)
        {
            if (string.IsNullOrWhiteSpace(original) || string.IsNullOrWhiteSpace(candidate)) return false;

            if (string.Equals(original, candidate, StringComparison.OrdinalIgnoreCase)) return true;

            var simplifiedOriginal = SimplifyTitle(original);
            var simplifiedCandidate = SimplifyTitle(candidate);
            if (!string.IsNullOrEmpty(simplifiedOriginal) && simplifiedOriginal == simplifiedCandidate)
                return true;

            // Prefix only for reasonably long titles (avoids fuzzy Contains false positives)
            if (simplifiedOriginal.Length >= 8 && simplifiedCandidate.Length >= 8 &&
                (simplifiedCandidate.StartsWith(simplifiedOriginal, StringComparison.Ordinal) ||
                 simplifiedOriginal.StartsWith(simplifiedCandidate, StringComparison.Ordinal)))
                return true;

            return false;
        }

        private static IntPtr FindWindowFallback(WindowInfo info)
        {
            if (info == null) return IntPtr.Zero;
            IntPtr bestMatch = IntPtr.Zero;
            string? bestMatchTitle = null;
            uint desiredPid = info.ProcessId;
            string targetTitle = info.Title ?? string.Empty;

            EnumWindows((hWnd, _) =>
            {
                if (!IsWindowVisible(hWnd)) return true;
                if (!IsWindow(hWnd)) return true;

                uint windowPid = 0;
                GetWindowThreadProcessId(hWnd, out windowPid);

                var title = GetWindowTitleSafe(hWnd);
                if (string.IsNullOrWhiteSpace(title)) return true;

                var pidMatches = desiredPid != 0 && windowPid == desiredPid;
                var titleMatches = TitleMatches(targetTitle, title);

                if (pidMatches || titleMatches)
                {
                    bestMatch = hWnd;
                    bestMatchTitle = title;
                    if (windowPid != 0) info.ProcessId = windowPid;
                    // Prefer exact process match; stop enumeration when found
                    if (pidMatches) return false;
                }

                return true;
            }, IntPtr.Zero);

            if (bestMatch != IntPtr.Zero && !string.IsNullOrWhiteSpace(bestMatchTitle))
            {
                info.UpdateTitle(bestMatchTitle);
            }

            return bestMatch;
        }

        private IntPtr ResolveHandle(ScheduleEntry entry)
        {
            if (entry?.TargetWindow == null) return IntPtr.Zero;

            // If the stored handle is still valid, use it.
            if (entry.TargetWindow.Handle != IntPtr.Zero && IsWindow(entry.TargetWindow.Handle))
                return entry.TargetWindow.Handle;

            // Refresh by process id first if we have one
            if (entry.TargetWindow.ProcessId != 0)
            {
                try
                {
                    using var process = Process.GetProcessById((int)entry.TargetWindow.ProcessId);
                    if (process?.MainWindowHandle != IntPtr.Zero && IsWindow(process.MainWindowHandle))
                    {
                        entry.TargetWindow.Handle = process.MainWindowHandle;
                        entry.TargetWindow.UpdateTitle(process.MainWindowTitle);
                        return entry.TargetWindow.Handle;
                    }
                }
                catch
                {
                    // Process may have exited; fall back to title matching
                }
            }

            // Otherwise, attempt to match by fuzzy title/visibility
            var fallback = FindWindowFallback(entry.TargetWindow);
            if (fallback != IntPtr.Zero && IsWindow(fallback))
            {
                entry.TargetWindow.Handle = fallback;
                if (string.IsNullOrWhiteSpace(entry.TargetWindow.Title))
                    entry.TargetWindow.UpdateTitle(GetWindowTitleSafe(fallback));
            }

            return entry.TargetWindow.Handle;
        }

        /// Tiny ALT tap to make Windows think "recent user input" happened.
        private static void AltNudge()
        {
            SendKeyVK(VK_MENU, false);
            SendKeyVK(VK_MENU, true);
        }

        private static void ShowWindowRestore(IntPtr hWnd)
        {
            ShowWindowAsync(hWnd, SW_SHOW);
            if (IsIconic(hWnd)) ShowWindowAsync(hWnd, SW_RESTORE);
        }

        private void FlashOnce(IntPtr hWnd)
        {
            var fw = new FLASHWINFO
            {
                cbSize = (uint)Marshal.SizeOf<FLASHWINFO>(),
                hwnd = hWnd,
                dwFlags = FLASHW_TRAY | FLASHW_TIMERNOFG,
                uCount = 3,
                dwTimeout = 0
            };
            FlashWindowEx(ref fw);
        }

        private async Task<bool> AttachThreadInputFocusAsync(IntPtr hWnd)
        {
            var currentThread = GetCurrentThreadId();

            var fg = GetForegroundWindow();
            uint fgThread = 0;
            if (fg != IntPtr.Zero) fgThread = GetWindowThreadProcessId(fg, out _);

            uint targetThread = GetWindowThreadProcessId(hWnd, out _);

            if (fgThread == 0 || targetThread == 0) return false;

            try
            {
                AttachThreadInput(currentThread, fgThread, true);
                AttachThreadInput(currentThread, targetThread, true);

                if (SetForegroundWindow(hWnd) && await WaitForForegroundAsync(hWnd, TimeSpan.FromMilliseconds(400)))
                    return true;
            }
            finally
            {
                AttachThreadInput(currentThread, targetThread, false);
                AttachThreadInput(currentThread, fgThread, false);
            }
            return false;
        }

        private static void TopMostFlick(IntPtr hWnd)
        {
            SetWindowPos(hWnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            SetWindowPos(hWnd, HWND_NOTOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
        }

        private async Task<bool> BringToFrontReliableAsync(IntPtr hWnd)
        {
            if (hWnd == IntPtr.Zero || !IsWindow(hWnd)) return false;

            ShowWindowRestore(hWnd);
            await Task.Delay(60);

            if (await TryRepeatedForegroundAsync(hWnd)) return true;

            AltNudge();
            if (await TryRepeatedForegroundAsync(hWnd)) return true;

            if (await AttachThreadInputFocusAsync(hWnd)) return true;

            TopMostFlick(hWnd);
            await Task.Delay(40);
            if (await TryRepeatedForegroundAsync(hWnd)) return true;

            FlashOnce(hWnd);
            return await WaitForForegroundAsync(hWnd, TimeSpan.FromMilliseconds(250));
        }

        private async Task<bool> TryRepeatedForegroundAsync(IntPtr hWnd, int attempts = 3)
        {
            for (int i = 0; i < attempts; i++)
            {
                if (await SetForegroundWithWaitAsync(hWnd, TimeSpan.FromMilliseconds(350)))
                    return true;
                await Task.Delay(40);
            }
            return false;
        }

        private async Task<bool> SetForegroundWithWaitAsync(IntPtr hWnd, TimeSpan waitDuration)
        {
            if (!SetForegroundWindow(hWnd)) return false;
            return await WaitForForegroundAsync(hWnd, waitDuration);
        }

        private static async Task<bool> WaitForForegroundAsync(IntPtr hWnd, TimeSpan timeout)
        {
            if (hWnd == IntPtr.Zero) return false;
            var sw = Stopwatch.StartNew();
            while (sw.Elapsed < timeout)
            {
                if (GetForegroundWindow() == hWnd) return true;
                await Task.Delay(20);
            }
            return GetForegroundWindow() == hWnd;
        }

        private static void PressVK(byte vk)
        {
            SendKeyVK(vk, false);
            SendKeyVK(vk, true);
        }

        private static void PressCombo(byte modifierVk, byte keyVk)
        {
            SendKeyVK(modifierVk, false);
            PressVK(keyVk);
            SendKeyVK(modifierVk, true);
        }

        private static byte VkFromLetter(char c)
        {
            char upper = char.ToUpperInvariant(c);
            if (upper < 'A' || upper > 'Z') return 0;
            return (byte)upper;
        }

        // Full INPUT layout (union must include mouse/hardware for correct cbSize on x64)
        [StructLayout(LayoutKind.Sequential)]
        internal struct INPUT
        {
            public int type;
            public InputUnion U;
        }

        [StructLayout(LayoutKind.Explicit)]
        internal struct InputUnion
        {
            [FieldOffset(0)] public MOUSEINPUT mi;
            [FieldOffset(0)] public KEYBDINPUT ki;
            [FieldOffset(0)] public HARDWAREINPUT hi;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct MOUSEINPUT
        {
            public int dx;
            public int dy;
            public uint mouseData;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct KEYBDINPUT
        {
            public ushort wVk;
            public ushort wScan;
            public uint dwFlags;
            public uint time;
            public IntPtr dwExtraInfo;
        }

        [StructLayout(LayoutKind.Sequential)]
        internal struct HARDWAREINPUT
        {
            public uint uMsg;
            public ushort wParamL;
            public ushort wParamH;
        }

        /// <summary>
        /// Runs keyboard actions with optional delay between each (not before the first).
        /// </summary>
        private static async Task ExecuteActionsAsync(IReadOnlyList<string> actions, double delaySeconds)
        {
            if (actions == null || actions.Count == 0) return;
            int last = actions.Count - 1;

            for (int i = 0; i < actions.Count; i++)
            {
                var token = actions[i];
                if (string.IsNullOrWhiteSpace(token)) continue;
                var t = token.ToUpperInvariant();

                if (t == "ENTER")
                {
                    PressEnter_Robust();
                }
                else if (t == "CTRL+ENTER")
                {
                    SendKeyVK(VK_CONTROL, false);
                    PressEnter_Robust();
                    SendKeyVK(VK_CONTROL, true);
                }
                else if (t == "TAB")
                {
                    if (!(SendKeyVK(VK_TAB, false) && SendKeyVK(VK_TAB, true)))
                    {
                        if (!SendUnicodeChar(0x0009))
                        {
                            try { SendKeys.SendWait("{TAB}"); } catch { /* ignore */ }
                        }
                    }
                }
                else if (t == "ALT+TAB")
                {
                    SendKeyVK(VK_MENU, false);
                    if (!(SendKeyVK(VK_TAB, false) && SendKeyVK(VK_TAB, true)))
                        try { SendKeys.SendWait("%{TAB}"); } catch { /* ignore */ }
                    SendKeyVK(VK_MENU, true);
                }
                else if (t.StartsWith("SHIFT+") || t.StartsWith("CTRL+") || t.StartsWith("ALT+"))
                {
                    if (t.Length == 7)
                    {
                        char ch = t[6];
                        if (char.IsLetter(ch))
                        {
                            byte vk = VkFromLetter(ch);
                            if (vk != 0)
                            {
                                if (t.StartsWith("SHIFT+")) PressCombo(VK_SHIFT, vk);
                                else if (t.StartsWith("CTRL+")) PressCombo(VK_CONTROL, vk);
                                else PressCombo(VK_MENU, vk);
                            }
                        }
                    }
                }

                if (i != last && delaySeconds > 0)
                    await Task.Delay((int)Math.Round(delaySeconds * 1000.0));

                Debug.WriteLine($"[Actions] Running token: {t}");
            }
        }

        private const byte VK_RETURN = 0x0D;

        private void chkTrayMode_CheckedChanged(object sender, EventArgs e)
        {
            UpdateTrayModeUI();
        }
    }

    // =========================
    // Data models
    // =========================

    /// <summary>
    /// Represents a scheduled task to be executed at a specific time.
    /// Includes the target window, message to send, and optional keyboard actions.
    /// </summary>
    public class ScheduleEntry
    {
        public DateTime ScheduledTime { get; set; }
        public string Message { get; set; }
        public WindowInfo TargetWindow { get; set; }

        /// <summary>
        /// List of keyboard actions to execute after typing the message.
        /// Examples: "ENTER", "CTRL+ENTER", "TAB", "CTRL+C"
        /// </summary>
        public List<string> Actions { get; set; } = new List<string>();

        /// <summary>
        /// Delay in seconds between consecutive actions (not before the first).
        /// Valid range: 0.5 to 5.0 seconds
        /// </summary>
        public double ActionDelaySeconds { get; set; } = 1.0;

        /// <summary>
        /// Prevents duplicate execution if the scheduler observes the same entry more than once.
        /// </summary>
        public bool HasExecuted { get; set; } = false;

        public ScheduleEntry(DateTime time, string message, WindowInfo target)
        {
            ScheduledTime = time;
            Message = message;
            TargetWindow = target;
        }

        public ScheduleEntry(DateTime time, string message, WindowInfo target, List<string> actions)
            : this(time, message, target)
        {
            Actions = actions ?? new List<string>();
        }
    }

    /// <summary>
    /// Represents an alarm that displays a countdown and alerts when due.
    /// </summary>
    public class AlarmEntry
    {
        public DateTime AlarmTime { get; set; }
        public string Message { get; set; }
        public bool HasAlerted { get; set; }

        public AlarmEntry(DateTime time, string message)
        {
            AlarmTime = time;
            Message = message;
        }
    }

    /// <summary>
    /// Represents a window with its title and handle for targeting keyboard input.
    /// </summary>
    public class WindowInfo
    {
        public string Title { get; set; } = "";
        public IntPtr Handle { get; set; }
        public uint ProcessId { get; set; }

        public void UpdateTitle(string? title)
        {
            if (!string.IsNullOrWhiteSpace(title))
                Title = title;
        }

        public override string ToString() => Title;
    }
}  