using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Windows.Forms;

namespace VideoGuardApp
{
    internal sealed class CurtainWindows : IDisposable, IMessageFilter
    {
        private readonly Action requestLock;
        private readonly List<CurtainForm> covers = new List<CurtainForm>();
        private readonly Dictionary<string, Panel> surfaces = new Dictionary<string, Panel>(StringComparer.OrdinalIgnoreCase);
        private readonly Timer zOrderTimer = new Timer { Interval = 125 };
        private static readonly uint ProcessId = GetCurrentProcessId();
        private CurtainForm primary;
        private bool active, requested, registered, filtering, cursorHidden, disposed;

        internal CurtainWindows(Action requestLock)
        {
            if (requestLock == null) throw new ArgumentNullException("requestLock");
            this.requestLock = requestLock;
            zOrderTimer.Tick += delegate
            {
                foreach (CurtainForm cover in covers) cover.KeepAboveOtherWindows();
            };
        }

        internal IntPtr GetVideoHandle(DisplayInfo display) { return surfaces[display.Id].Handle; }

        internal void ShowAll(IEnumerable<DisplayInfo> displays)
        {
            if (disposed) throw new ObjectDisposedException("CurtainWindows");
            if (active) return;

            foreach (DisplayInfo display in displays)
            {
                CurtainForm cover = new CurtainForm(this, display);
                covers.Add(cover);
                surfaces.Add(display.Id, cover.VideoSurface);
                if (display.IsPrimary) primary = cover;
            }
            if (primary == null) throw new InvalidOperationException("Windows 没有报告主显示器。");

            // VLC has its own native child window and input thread. Receive device
            // button transitions on our UI thread regardless of which screen is clicked.
            if (!RegisterDevices(primary.Handle, InputSink))
                throw new Win32Exception(Marshal.GetLastWin32Error(), "无法接收播放期间的键盘或鼠标通知。");
            registered = true;
            Application.AddMessageFilter(this);
            filtering = true;

            foreach (CurtainForm cover in covers)
                if (cover != primary) cover.ShowCover();
            primary.ShowCover();
            primary.Activate();
            Cursor.Hide();
            cursorHidden = true;
            active = true;
            zOrderTimer.Start();
        }

        internal void ShowLockError()
        {
            if (primary != null && !disposed) primary.ShowLockError();
        }

        private void RequestLock()
        {
            if (!active || requested) return;
            requested = true;
            requestLock();
        }

        bool IMessageFilter.PreFilterMessage(ref Message message)
        {
            // Includes touch, accessibility input and messages to WinForms children.
            if (!active || !IsPressMessage(message.Msg)) return false;
            RequestLock();
            return true;
        }

        private static bool IsPressMessage(int message)
        {
            switch (message)
            {
                case 0x0100: // WM_KEYDOWN
                case 0x0104: // WM_SYSKEYDOWN
                case 0x0201: // WM_LBUTTONDOWN
                case 0x0204: // WM_RBUTTONDOWN
                case 0x0207: // WM_MBUTTONDOWN
                case 0x020B: // WM_XBUTTONDOWN
                case 0x0246: // WM_POINTERDOWN
                    return true;
                default:
                    return false;
            }
        }

        private sealed class CurtainForm : Form
        {
            private readonly CurtainWindows owner;
            private readonly bool isPrimary;
            private readonly Rectangle displayBounds;
            internal readonly Panel VideoSurface;
            private Label error;
            private IntPtr persistentOccluder;
            private long lastRaise;

            internal CurtainForm(CurtainWindows owner, DisplayInfo display)
            {
                this.owner = owner;
                isPrimary = display.IsPrimary;
                displayBounds = display.Bounds;
                AutoScaleMode = AutoScaleMode.None;
                FormBorderStyle = FormBorderStyle.None;
                StartPosition = FormStartPosition.Manual;
                ShowInTaskbar = false;
                TopMost = true;
                BackColor = Color.Black;
                Bounds = displayBounds;
                Text = "VideoGuard · 显示器 " + display.Number;
                VideoSurface = new Panel { Dock = DockStyle.Fill, BackColor = Color.Black };
                Controls.Add(VideoSurface);
            }

            protected override bool ShowWithoutActivation { get { return !isPrimary; } }

            internal void ShowCover()
            {
                Show();
                // A newly created form may have been DPI-scaled by Windows when
                // first moved onto its monitor. Set its final physical bounds.
                if (!SetWindowPos(Handle, new IntPtr(-1), displayBounds.X, displayBounds.Y,
                    displayBounds.Width, displayBounds.Height, 0x0050 /* SWP_SHOWWINDOW | SWP_NOACTIVATE */))
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "无法覆盖显示器。");
            }

            internal void KeepAboveOtherWindows()
            {
                IntPtr occluder = FindOccluder();
                if (occluder == IntPtr.Zero) return;
                long now = Stopwatch.GetTimestamp();
                // Some system surfaces have their own ordering rules. If the
                // same window stays above us even after a raise, retry sparingly.
                if (occluder == persistentOccluder && now - lastRaise < Stopwatch.Frequency)
                    return;
                const uint raiseOnly = 0x0001 | 0x0002 | 0x0010 | 0x0200;
                // SWP_NOSIZE | SWP_NOMOVE | SWP_NOACTIVATE | SWP_NOOWNERZORDER
                SetWindowPos(Handle, new IntPtr(-1), 0, 0, 0, 0, raiseOnly);
                lastRaise = now;
                persistentOccluder = FindOccluder();
            }

            private IntPtr FindOccluder()
            {
                // Walk only the part of this desktop's Z order above our cover.
                // Bound the walk in case other threads reorder HWNDs concurrently.
                IntPtr window = GetWindow(Handle, 3 /* GW_HWNDPREV */);
                for (int step = 0; window != IntPtr.Zero && step < 256; step++)
                {
                    uint pid;
                    NativeRect rect;
                    int cloaked;
                    if (IsWindowVisible(window) && GetWindowThreadProcessId(window, out pid) != 0
                        && pid != ProcessId && GetWindowRect(window, out rect)
                        && rect.Right > rect.Left && rect.Bottom > rect.Top
                        && displayBounds.IntersectsWith(Rectangle.FromLTRB(rect.Left, rect.Top, rect.Right, rect.Bottom))
                        && (DwmGetWindowAttribute(window, 14 /* DWMWA_CLOAKED */, out cloaked, 4) != 0 || cloaked == 0))
                        return window;
                    window = GetWindow(window, 3);
                }
                return IntPtr.Zero;
            }

            internal void ShowLockError()
            {
                if (error != null) return;
                VideoSurface.Hide();
                error = new Label {
                    Dock = DockStyle.Fill, BackColor = Color.Black, ForeColor = Color.White,
                    TextAlign = ContentAlignment.MiddleCenter, Font = SystemFonts.MessageBoxFont,
                    Text = "Windows 尚未锁定，正在重试。\r\n你也可以按 Win+L 立即锁定。"
                };
                Controls.Add(error);
                error.BringToFront();
            }

            protected override void OnFormClosing(FormClosingEventArgs e)
            {
                if (owner.active && e.CloseReason == CloseReason.UserClosing)
                {
                    e.Cancel = true;
                    owner.RequestLock();
                }
                base.OnFormClosing(e);
            }

            protected override void WndProc(ref Message m)
            {
                if (owner != null && owner.active)
                {
                    if (m.Msg == 0x00FF /* WM_INPUT */)
                    {
                        bool pressed = IsRawPress(m.LParam);
                        base.WndProc(ref m); // Windows cleans up foreground raw input here.
                        if (pressed) owner.RequestLock();
                        return;
                    }
                    if (IsPressMessage(m.Msg))
                    {
                        owner.RequestLock();
                        return;
                    }
                    if (m.Msg == 0x0112 /* WM_SYSCOMMAND */ && IsOrdinaryScreenSaver(m.WParam))
                        return;
                }
                base.WndProc(ref m);
            }
        }

        private static bool IsOrdinaryScreenSaver(IntPtr command)
        {
            long value = command.ToInt64();
            if ((value & 0xFFF0) != 0xF140 /* SC_SCREENSAVE */ || (value & 1) != 0)
                return false;
            int secure;
            return SystemParametersInfo(0x0076 /* SPI_GETSCREENSAVESECURE */, 0, out secure, 0)
                && secure == 0;
        }

        private const uint InputSink = 0x0100, RemoveDevice = 1;

        [StructLayout(LayoutKind.Sequential)]
        private struct RawDevice
        {
            public ushort UsagePage, Usage;
            public uint Flags;
            public IntPtr Target;
        }

        private static bool RegisterDevices(IntPtr target, uint flags)
        {
            RawDevice[] devices = {
                new RawDevice { UsagePage = 1, Usage = 2, Flags = flags, Target = target }, // mouse
                new RawDevice { UsagePage = 1, Usage = 6, Flags = flags, Target = target }  // keyboard
            };
            return RegisterRawInputDevices(devices, 2, (uint)Marshal.SizeOf(typeof(RawDevice)));
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawHeader
        {
            public uint Type, Size;
            public IntPtr Device, Parameter;
        }

        [StructLayout(LayoutKind.Explicit, Size = 24)]
        private struct RawFlags
        {
            [FieldOffset(2)] public ushort KeyboardFlags;
            [FieldOffset(4)] public ushort MouseButtons;
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct RawPacket
        {
            public RawHeader Header;
            public RawFlags Flags;
        }

        private static readonly uint HeaderSize = (uint)Marshal.SizeOf(typeof(RawHeader));
        private static readonly uint PacketSize = (uint)Marshal.SizeOf(typeof(RawPacket));

        private static bool IsRawPress(IntPtr handle)
        {
            uint size = PacketSize;
            RawPacket packet;
            uint copied = GetRawInputData(handle, 0x10000003 /* RID_INPUT */, out packet, ref size, HeaderSize);
            if (copied == uint.MaxValue || copied < HeaderSize + 6) return false;
            if (packet.Header.Type == 1) return (packet.Flags.KeyboardFlags & 1 /* RI_KEY_BREAK */) == 0;
            // Left, right, middle, X1 or X2 down. Mouse motion, scroll and button-up are ignored.
            return packet.Header.Type == 0 && (packet.Flags.MouseButtons & 0x0155) != 0;
        }

        public void Dispose()
        {
            if (disposed) return;
            disposed = true;
            active = false;
            zOrderTimer.Dispose();
            if (cursorHidden) Cursor.Show();
            if (filtering) Application.RemoveMessageFilter(this);
            if (registered) RegisterDevices(IntPtr.Zero, RemoveDevice);
            foreach (CurtainForm cover in covers) cover.Dispose();
            covers.Clear();
            surfaces.Clear();
        }

        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool RegisterRawInputDevices([In] RawDevice[] devices, uint count, uint size);
        [DllImport("user32.dll")]
        private static extern uint GetRawInputData(IntPtr handle, uint command, out RawPacket packet,
            ref uint size, uint headerSize);
        [DllImport("user32.dll", SetLastError = true)]
        private static extern bool SetWindowPos(IntPtr hwnd, IntPtr insertAfter, int x, int y,
            int width, int height, uint flags);
        [StructLayout(LayoutKind.Sequential)]
        private struct NativeRect { public int Left, Top, Right, Bottom; }
        [DllImport("kernel32.dll")]
        private static extern uint GetCurrentProcessId();
        [DllImport("user32.dll")]
        private static extern IntPtr GetWindow(IntPtr hwnd, uint command);
        [DllImport("user32.dll")]
        private static extern bool IsWindowVisible(IntPtr hwnd);
        [DllImport("user32.dll")]
        private static extern uint GetWindowThreadProcessId(IntPtr hwnd, out uint processId);
        [DllImport("user32.dll")]
        private static extern bool GetWindowRect(IntPtr hwnd, out NativeRect rect);
        [DllImport("dwmapi.dll")]
        private static extern int DwmGetWindowAttribute(IntPtr hwnd, int attribute, out int value, int size);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)]
        private static extern bool SystemParametersInfo(uint action, uint parameter, out int value, uint flags);
    }
}
