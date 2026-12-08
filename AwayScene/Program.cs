using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Drawing;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Threading;
using System.Windows.Forms;

[assembly: AssemblyTitle("AwayScene")]
[assembly: AssemblyProduct("AwayScene")]
[assembly: AssemblyVersion("1.0.0.0")]
[assembly: AssemblyFileVersion("1.0.0.0")]

namespace AwaySceneApp
{
    internal static class Program
    {
        [STAThread]
        private static void Main(string[] args)
        {
            bool first;
            using (var instance = new Mutex(true, @"Local\AwayScene.Tray", out first))
            {
                if (!first)
                {
                    var existing = Native.FindWindow(null, MessageWindow.Title);
                    if (existing != IntPtr.Zero) Native.PostMessage(existing, MessageWindow.OpenSettingsMessage, IntPtr.Zero, IntPtr.Zero);
                    return;
                }
                Application.EnableVisualStyles();
                Application.SetCompatibleTextRenderingDefault(false);
                try
                {
                    using (var app = new GuardContext())
                    {
                        if (Array.Exists(args, arg => string.Equals(arg, "--settings", StringComparison.OrdinalIgnoreCase)))
                            app.OpenSettings();
                        Application.Run(app);
                    }
                }
                catch (Exception ex)
                {
                    MessageBox.Show(ex.Message, "AwayScene 启动失败", MessageBoxButtons.OK, MessageBoxIcon.Error);
                }
            }
        }
    }

    internal sealed class Hotkey
    {
        internal readonly Keys Key;
        internal readonly uint Modifiers;
        internal readonly string Label;

        private Hotkey(Keys key, uint modifiers, string label)
        {
            Key = key;
            Modifiers = modifiers;
            Label = label;
        }

        internal static Hotkey Parse(string text)
        {
            uint modifiers = 0;
            string[] parts = text.Split('+');
            for (int i = 0; i < parts.Length - 1; i++)
            {
                uint flag;
                switch (parts[i].Trim().ToUpperInvariant())
                {
                    case "CTRL": flag = 2; break;
                    case "ALT": flag = 1; break;
                    case "SHIFT": flag = 4; break;
                    default: throw BadHotkey();
                }
                if ((modifiers & flag) != 0) throw BadHotkey();
                modifiers |= flag;
            }
            string last = parts[parts.Length - 1].Trim().ToUpperInvariant();
            Keys key;
            if (last.Length == 1 && last[0] >= 'A' && last[0] <= 'Z')
                key = (Keys)last[0];
            else if (last.Length == 1 && last[0] >= '0' && last[0] <= '9')
                key = (Keys)last[0];
            else if (!last.StartsWith("F", StringComparison.Ordinal) || !Enum.TryParse(last, true, out key)
                || key < Keys.F1 || key > Keys.F24 || key == Keys.F12)
                throw BadHotkey();
            if (modifiers == 0) throw BadHotkey();
            string label = ((modifiers & 2) != 0 ? "Ctrl+" : "") + ((modifiers & 1) != 0 ? "Alt+" : "")
                + ((modifiers & 4) != 0 ? "Shift+" : "") + last;
            return new Hotkey(key, modifiers, label);
        }

        internal bool IsStillDown()
        {
            return Down(Key) || ((Modifiers & 2) != 0 && Down(Keys.ControlKey))
                || ((Modifiers & 1) != 0 && Down(Keys.Menu)) || ((Modifiers & 4) != 0 && Down(Keys.ShiftKey));
        }

        private static bool Down(Keys key) { return Native.GetAsyncKeyState((int)key) < 0; }
        private static FormatException BadHotkey()
        {
            return new FormatException("请组合 Ctrl、Alt 或 Shift 与字母、数字或功能键，例如 Ctrl+Alt+F9。F12 是系统保留键。");
        }
    }

    internal sealed class GuardContext : ApplicationContext
    {
        private readonly string root = AppDomain.CurrentDomain.BaseDirectory;
        private int hotkeyId = 1;
        private Hotkey hotkey;
        private GuardSettings settings;
        private SettingsWindow settingsWindow;
        private readonly ToolStripMenuItem playItem;
        private readonly Icon appIcon;
        private readonly NotifyIcon tray;
        private readonly ContextMenuStrip menu;
        private readonly MessageWindow messages;
        private readonly System.Windows.Forms.Timer releaseTimer = new System.Windows.Forms.Timer { Interval = 25 };
        private readonly System.Windows.Forms.Timer lockTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        private CurtainWindows curtains;
        private VideoPlayer.Engine engine;
        private readonly Dictionary<VideoPlayer, DisplayInfo> players = new Dictionary<VideoPlayer, DisplayInfo>();
        private bool pendingLock;
        private bool subscribed;
        private bool registered;
        private bool disposed;
        private string playError;

        internal GuardContext()
        {
            settings = GuardSettings.Load(root);
            messages = new MessageWindow(HandleMessage);
            menu = new ContextMenuStrip();
            appIcon = Icon.ExtractAssociatedIcon(Application.ExecutablePath) ?? (Icon)SystemIcons.Application.Clone();
            tray = new NotifyIcon { Text = "AwayScene", Icon = appIcon,
                ContextMenuStrip = menu };
            playItem = new ToolStripMenuItem("开始播放", null, delegate { StartVideo(); });
            try
            {
                subscribed = Native.WTSRegisterSessionNotification(messages.Handle, 0);
                if (!subscribed) throw new Win32Exception(Marshal.GetLastWin32Error(), "Windows 锁屏通知注册失败。请重新启动 AwayScene。");
                try { hotkey = Hotkey.Parse(settings.Shortcut); }
                catch (FormatException) { hotkey = null; }
                registered = hotkey != null && RegisterShortcut(hotkeyId, hotkey);
                releaseTimer.Tick += delegate { if (hotkey != null && !hotkey.IsStillDown()) { releaseTimer.Stop(); StartVideo(); } };
                lockTimer.Tick += delegate { if (pendingLock) { if (curtains != null) curtains.ShowLockError(); Native.LockWorkStation(); } };
                menu.Items.Add("打开设置", null, delegate { OpenSettings(); });
                menu.Items.Add(playItem);
                menu.Items.Add(new ToolStripSeparator());
                menu.Items.Add("退出 AwayScene", null, delegate { if (curtains == null && !pendingLock) ExitThread(); });
                tray.DoubleClick += delegate { OpenSettings(); };
                UpdateTray();
                tray.Visible = true;
                if (!registered) tray.ShowBalloonTip(6000, "AwayScene", "快捷键未启用。请在托盘菜单的「打开设置」中选择其他组合。", ToolTipIcon.Warning);
            }
            catch { Dispose(); throw; }
        }

        private bool RegisterShortcut(int id, Hotkey key)
        {
            return Native.RegisterHotKey(messages.Handle, id, key.Modifiers | 0x4000, (uint)key.Key);
        }

        private void UpdateTray()
        {
            playItem.Text = registered ? "开始播放（" + hotkey.Label + "）" : "开始播放";
            tray.Text = registered ? "AwayScene  " + hotkey.Label : "AwayScene · 快捷键未启用";
        }

        internal void OpenSettings()
        {
            if (disposed || pendingLock || curtains != null) return;
            if (settingsWindow == null)
            {
                try
                {
                    var editor = new SettingsWindow(root, GuardSettings.Scan(root, settings), ApplySettings);
                    editor.Closed += delegate { settingsWindow = null; };
                    settingsWindow = editor;
                    editor.Show();
                }
                catch (Exception ex)
                {
                    settingsWindow = null;
                    MessageBox.Show("无法打开设置。\r\n" + ex.GetBaseException().Message, "AwayScene", MessageBoxButtons.OK, MessageBoxIcon.Warning);
                    return;
                }
            }
            if (settingsWindow.WindowState == System.Windows.WindowState.Minimized)
                settingsWindow.WindowState = System.Windows.WindowState.Normal;
            settingsWindow.Activate();
        }

        private string ApplySettings(GuardSettings draft)
        {
            Hotkey candidate;
            try { candidate = Hotkey.Parse(draft.Shortcut ?? ""); }
            catch (FormatException ex) { return ex.Message; }
            bool change = !registered || candidate.Label != hotkey.Label;
            int newId = hotkeyId == 1 ? 2 : 1;
            if (change && !RegisterShortcut(newId, candidate))
                return candidate.Label + " 已被占用或受系统保留，请换一组快捷键。";
            draft.Shortcut = candidate.Label;
            try { draft.Save(root); }
            catch (Exception ex)
            {
                if (change) Native.UnregisterHotKey(messages.Handle, newId);
                return "无法保存设置。" + ex.GetBaseException().Message;
            }
            if (change)
            {
                releaseTimer.Stop();
                if (registered) Native.UnregisterHotKey(messages.Handle, hotkeyId);
                hotkeyId = newId;
            }
            hotkey = candidate;
            registered = true;
            settings = draft;
            UpdateTray();
            return null;
        }

        private void HandleMessage(int msg, IntPtr param)
        {
            if (msg == MessageWindow.OpenSettingsMessage) { OpenSettings(); return; }
            if (msg == 0x0312 && registered && param.ToInt32() == hotkeyId) // WM_HOTKEY
            {
                if (settingsWindow != null && settingsWindow.IsRecordingShortcut) return;
                if (curtains != null) RequestLock();
                else if (!pendingLock) releaseTimer.Start();
            }
            else if (msg == 0x02B1) // WM_WTSSESSION_CHANGE, registered for this session only
            {
                int change = param.ToInt32();
                if (change == 7 || change == 8) // WTS_SESSION_LOCK / UNLOCK
                {
                    releaseTimer.Stop();
                    EndPresentation();
                    if (change == 8 && playError != null)
                    {
                        tray.ShowBalloonTip(4500, "AwayScene", playError, ToolTipIcon.Warning);
                        playError = null;
                    }
                }
            }
            else if (msg == 0x007E && curtains != null) RequestLock(); // WM_DISPLAYCHANGE
        }

        private void StartVideo()
        {
            if (curtains != null || pendingLock) return;
            try
            {
                var displays = DisplayInfo.GetActive();
                curtains = new CurtainWindows(RequestLock);
                curtains.ShowAll(displays);
                if (pendingLock) return;
                Native.SetThreadExecutionState(0x80000002); // Keep the display on during playback.
                GuardSettings scanned = null;
                foreach (DisplayInfo display in displays)
                {
                    string source = settings.GetSource(display.Id, display.IsPrimary);
                    if (String.IsNullOrEmpty(source)) continue;
                    if (scanned == null) scanned = GuardSettings.Scan(root, settings);
                    if (engine == null) engine = new VideoPlayer.Engine();
                    StartDisplay(display, source, scanned);
                }
                // An explicitly black layout is a valid presentation with no decoders.
                if (scanned != null && players.Count == 0) RequestLock();
            }
            catch (Exception ex)
            {
                playError = "启动播放失败。" + ex.Message;
                RequestLock();
            }
        }

        private void StartDisplay(DisplayInfo display, string source, GuardSettings scanned)
        {
            var clips = source == GuardSettings.PlaylistSource ? scanned.Clips :
                scanned.Clips.FindAll(clip => String.Equals(clip.FileName, source, StringComparison.OrdinalIgnoreCase));
            var player = new VideoPlayer(engine, curtains.GetVideoHandle(display), root, clips, scanned.Shuffle);
            try
            {
                if (player.TryStartNext())
                {
                    players.Add(player, display);
                    player.PlaybackFailed += OnPlaybackFailed;
                    return;
                }
            }
            catch (InvalidOperationException) { } // The output could not be created on this display.
            player.Dispose();
            ReportDisplayFailure(display);
        }

        private void OnPlaybackFailed(object sender, EventArgs args)
        {
            var player = (VideoPlayer)sender;
            DisplayInfo display = players[player];
            players.Remove(player);
            player.Dispose(); // Removing the video layers reveals this screen's black curtain.
            ReportDisplayFailure(display);
            if (players.Count == 0) RequestLock();
        }

        private void ReportDisplayFailure(DisplayInfo display)
        {
            playError = "显示器 " + display.Number + " 的视频无法播放。请检查设置中的分配和 PlayList 文件夹。";
        }

        private void RequestLock()
        {
            if (pendingLock || disposed) return;
            pendingLock = true;
            releaseTimer.Stop();
            // This API only initiates locking. Keep all windows until Windows notifies us.
            bool initiated = Native.LockWorkStation();
            if (!initiated && curtains != null) curtains.ShowLockError();
            lockTimer.Start();
        }

        private void EndPresentation()
        {
            lockTimer.Stop();
            pendingLock = false;
            if (curtains == null && engine == null) return;
            try
            {
                foreach (VideoPlayer player in players.Keys) player.Dispose();
                players.Clear();
                if (engine != null) engine.Dispose();
            }
            finally
            {
                engine = null;
                if (curtains != null) curtains.Dispose();
                curtains = null;
                Native.SetThreadExecutionState(0x80000000);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing && !disposed)
            {
                disposed = true;
                releaseTimer.Stop();
                EndPresentation();
                if (settingsWindow != null) settingsWindow.Close();
                if (registered) Native.UnregisterHotKey(messages.Handle, hotkeyId);
                if (subscribed) Native.WTSUnRegisterSessionNotification(messages.Handle);
                tray.Visible = false;
                tray.Dispose();
                appIcon.Dispose();
                menu.Dispose();
                releaseTimer.Dispose();
                lockTimer.Dispose();
                messages.DestroyHandle();
            }
            base.Dispose(disposing);
        }
    }

    internal sealed class MessageWindow : NativeWindow
    {
        internal const string Title = "AwayScene.Messages";
        internal static readonly int OpenSettingsMessage = Native.RegisterWindowMessage("AwayScene.OpenSettings.70480dbe");
        private readonly Action<int, IntPtr> notify;
        internal MessageWindow(Action<int, IntPtr> notify)
        {
            this.notify = notify;
            CreateHandle(new CreateParams { Caption = Title, ExStyle = 0x80 });
        }
        protected override void WndProc(ref Message m)
        {
            if (m.Msg == 0x0312 || m.Msg == 0x02B1 || m.Msg == 0x007E || m.Msg == OpenSettingsMessage) notify(m.Msg, m.WParam);
            base.WndProc(ref m);
        }
    }

    internal static class Native
    {
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool RegisterHotKey(IntPtr hwnd, int id, uint modifiers, uint key);
        [DllImport("user32.dll")] internal static extern bool UnregisterHotKey(IntPtr hwnd, int id);
        [DllImport("user32.dll")] internal static extern short GetAsyncKeyState(int key);
        [DllImport("user32.dll", SetLastError = true)] internal static extern bool LockWorkStation();
        [DllImport("wtsapi32.dll", SetLastError = true)] internal static extern bool WTSRegisterSessionNotification(IntPtr hwnd, uint flags);
        [DllImport("wtsapi32.dll")] internal static extern bool WTSUnRegisterSessionNotification(IntPtr hwnd);
        [DllImport("kernel32.dll")] internal static extern uint SetThreadExecutionState(uint flags);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern IntPtr FindWindow(string cls, string title);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern int RegisterWindowMessage(string name);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] internal static extern bool PostMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam);
    }
}
