using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Forms;

namespace VideoGuardApp
{
    internal sealed class VideoPlayer : IDisposable
    {
        private readonly List<ClipSettings> files;
        private readonly Queue<ClipSettings> remaining = new Queue<ClipSettings>();
        private readonly bool shuffle;
        private readonly Random random = new Random();
        private readonly Timer timer = new Timer();
        private readonly IntPtr window;
        private readonly string playlist;
        private readonly Engine engine;
        private Surface front, back;
        private string crop;
        private ClipSettings lastSelected;
        private int additionalPlays;
        private bool disposed;

        internal event EventHandler PlaybackFailed;
        internal bool HasDecodedFrame { get { return front != null && front.Decoded; } }

        // Independent outputs share the decoder runtime, but never a media player or a render surface.
        internal sealed class Engine : IDisposable
        {
            internal readonly IntPtr Handle;
            internal Engine()
            {
                string[] options = { "--quiet", "--intf=dummy", "--no-audio", "--no-video-title-show",
                                     "--no-snapshot-preview", "--no-disable-screensaver", "--stats" };
                Handle = Vlc.libvlc_new(options.Length, options);
                if (Handle == IntPtr.Zero) throw new InvalidOperationException("VLC 初始化失败。");
            }

            public void Dispose() { Vlc.libvlc_release(Handle); }
        }

        internal VideoPlayer(Engine engine, IntPtr renderHwnd, string installDir, IEnumerable<ClipSettings> clips, bool shuffle)
        {
            this.engine = engine;
            window = renderHwnd;
            playlist = Path.Combine(installDir, "PlayList");
            files = new List<ClipSettings>(clips);
            this.shuffle = shuffle;
            timer.Interval = 40;
            timer.Tick += CheckPlayback;
        }

        private bool Open()
        {
            ClientRect size;
            if (!GetClientRect(window, out size) || size.Right <= 0 || size.Bottom <= 0 ||
                files.Count == 0)
                return false;

            crop = string.Format(CultureInfo.InvariantCulture, "{0}:{1}", size.Right, size.Bottom);
            front = new Surface(engine.Handle, Control.FromHandle(window), crop);
            return true;
        }

        private void Refill()
        {
            if (shuffle)
            {
                for (int i = files.Count - 1; i > 0; --i)
                {
                    int j = random.Next(i + 1);
                    ClipSettings temp = files[i];
                    files[i] = files[j];
                    files[j] = temp;
                }
                if (files.Count > 1 && files[0] == lastSelected)
                {
                    files[0] = files[1];
                    files[1] = lastSelected;
                }
            }
            foreach (ClipSettings clip in files)
                remaining.Enqueue(clip);
        }

        private bool StartFile(Surface surface)
        {
            while (files.Count > 0)
            {
                if (additionalPlays > 0 && files.Contains(lastSelected))
                    additionalPlays--;
                else
                {
                    if (remaining.Count == 0)
                        Refill();
                    ClipSettings clip = remaining.Dequeue();
                    if (!files.Contains(clip))
                        continue;
                    lastSelected = clip;
                    additionalPlays = clip.Plays - 1;
                }
                string path = Path.Combine(playlist, lastSelected.FileName);
                if (surface.Start(path, lastSelected, files.Count == 1))
                    return true;
                files.Remove(lastSelected);
            }
            return false;
        }

        internal bool TryStartNext()
        {
            if (disposed)
                return false;
            if (front == null)
            {
                try { if (!Open()) return false; }
                catch (IOException) { return false; }
                catch (UnauthorizedAccessException) { return false; }
                catch (DllNotFoundException) { return false; }
                catch (BadImageFormatException) { return false; }
                catch (EntryPointNotFoundException) { return false; }
            }
            if (!StartFile(front))
                return false;
            timer.Start();
            return true;
        }

        private void CheckPlayback(object sender, EventArgs args)
        {
            var state = front.Status();
            if (state == Vlc.State.Error)
                files.Remove(front.Clip);
            bool finished = state == Vlc.State.Error || state == Vlc.State.Ended ||
                            state == Vlc.State.Paused;
            if ((back == null || back.Path == null) && !finished &&
                (front.NativeRepeat || !front.NearEnd()))
                return;
            if (files.Count == 0)
            {
                Fail();
                return;
            }

            if (back == null)
            {
                try { back = new Surface(engine.Handle, Control.FromHandle(window), crop); }
                catch (InvalidOperationException) { Fail(); return; }
                // Always render the incoming frame under the outgoing image first.
                back.Layer.SendToBack();
            }
            if (back.Path == null && !StartFile(back))
            {
                Fail();
                return;
            }
            var nextState = back.Status();
            if (nextState == Vlc.State.Error || (nextState == Vlc.State.Ended && !back.Presented))
            {
                files.Remove(back.Clip);
                back.Stop();
                return;
            }
            if (!back.Presented)
                return;
            if (!finished)
            {
                back.HoldStart();
                return;
            }

            Surface old = front;
            front = back;
            back = old;
            front.Show();
            // Only destroy the outgoing vout after the ready incoming layer covers it.
            old.Stop();
            if (front.NativeRepeat)
            {
                old.Dispose();
                back = null;
            }
        }

        private void Fail()
        {
            timer.Stop();
            EventHandler handler = PlaybackFailed;
            if (handler != null)
                handler(this, EventArgs.Empty);
        }

        public void Dispose()
        {
            if (disposed)
                return;
            disposed = true;
            timer.Dispose();
            if (back != null) back.Dispose();
            if (front != null) front.Dispose();
        }

        private sealed class Surface : IDisposable
        {
            internal readonly Panel Layer;
            private readonly IntPtr instance, player;
            private readonly Stopwatch age = new Stopwatch();
            private IntPtr media;
            private bool held, resuming;
            internal string Path { get; private set; }
            internal ClipSettings Clip { get; private set; }
            internal bool NativeRepeat { get; private set; }
            internal bool Decoded { get; private set; }
            internal bool Presented { get; private set; }

            internal Surface(IntPtr instance, Control parent, string crop)
            {
                this.instance = instance;
                Layer = new Panel { Dock = DockStyle.Fill, BackColor = System.Drawing.Color.Black };
                parent.Controls.Add(Layer);
                player = Vlc.libvlc_media_player_new(instance);
                if (player == IntPtr.Zero)
                {
                    Layer.Dispose();
                    throw new InvalidOperationException("VLC 无法创建视频播放器。");
                }
                Vlc.libvlc_media_player_set_hwnd(player, Layer.Handle);
                Vlc.libvlc_video_set_crop_geometry(player, crop);
                Vlc.libvlc_video_set_key_input(player, 0);
                Vlc.libvlc_video_set_mouse_input(player, 0);
            }

            internal bool Start(string path, ClipSettings clip, bool repeat)
            {
                Stop();
                Path = path;
                Clip = clip;
                NativeRepeat = repeat;
                media = Vlc.libvlc_media_new_path(instance, Encoding.UTF8.GetBytes(path + "\0"));
                if (media == IntPtr.Zero)
                    return false;
                // VLC 3 repeats a seekable input in-place; -1 is not a valid repeat count.
                // For different clips retain the final image until the next output is ready.
                Vlc.libvlc_media_add_option(media, repeat ? ":input-repeat=65535" : ":play-and-pause");
                Vlc.libvlc_media_player_set_media(player, media);
                Vlc.libvlc_media_player_set_rate(player, (float)clip.Rate);
                age.Restart();
                return Vlc.libvlc_media_player_play(player) == 0;
            }

            internal bool NearEnd()
            {
                if (!Presented) return false;
                long length = Vlc.libvlc_media_player_get_length(player);
                long current = Vlc.libvlc_media_player_get_time(player);
                return current >= 0 && length > 0 && length - current <= 1500 * Clip.Rate;
            }

            internal Vlc.State Status()
            {
                if (!Presented)
                {
                    Vlc.MediaStats stats;
                    if (Vlc.libvlc_media_get_stats(media, out stats) != 0)
                    {
                        Decoded = stats.DecodedVideo > 0;
                        Presented = stats.DisplayedPictures > 0;
                    }
                }
                Vlc.State state = Vlc.libvlc_media_player_get_state(player);
                if (state == Vlc.State.Stopped || (!Presented &&
                    (state == Vlc.State.Ended || age.Elapsed.TotalSeconds >= 12)))
                    return Vlc.State.Error;
                // set_pause is asynchronous; a just-promoted standby may still report Paused.
                if (resuming)
                {
                    if (state != Vlc.State.Paused || age.ElapsedMilliseconds >= 500)
                        resuming = false;
                    else
                        return Vlc.State.Playing;
                }
                return state;
            }

            internal void HoldStart()
            {
                if (held) return;
                held = true;
                Vlc.libvlc_media_player_set_pause(player, 1);
                if (Vlc.libvlc_media_player_is_seekable(player) != 0)
                    Vlc.libvlc_media_player_set_time(player, 0);
            }

            internal void Show()
            {
                Layer.BringToFront();
                if (held)
                {
                    resuming = true;
                    age.Restart();
                    Vlc.libvlc_media_player_set_pause(player, 0);
                    held = false;
                }
            }

            internal void Stop()
            {
                if (media != IntPtr.Zero)
                {
                    Vlc.libvlc_media_player_stop(player);
                    Vlc.libvlc_media_release(media);
                    media = IntPtr.Zero;
                }
                Path = null;
                Clip = null;
                Presented = Decoded = held = resuming = false;
            }

            public void Dispose()
            {
                Stop();
                Vlc.libvlc_media_player_release(player);
                Layer.Dispose();
            }
        }

        [StructLayout(LayoutKind.Sequential)]
        private struct ClientRect
        {
            internal int Left, Top, Right, Bottom;
        }

        [DllImport("user32.dll")]
        private static extern bool GetClientRect(IntPtr window, out ClientRect rect);

        private static class Vlc
        {
            private const string Dll = "libvlc.dll";
            private const CallingConvention Cdecl = CallingConvention.Cdecl;
            internal enum State { NothingSpecial, Opening, Buffering, Playing, Paused, Stopped, Ended, Error }

            // The 3.x libvlc_media_stats_t ABI has 15 four-byte fields.
            [StructLayout(LayoutKind.Explicit, Size = 60)]
            internal struct MediaStats
            {
                [FieldOffset(24)] internal int DecodedVideo;
                [FieldOffset(32)] internal int DisplayedPictures;
            }

            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern IntPtr libvlc_new(int argc,
                [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr, SizeParamIndex = 0)] string[] argv);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_release(IntPtr instance);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern IntPtr libvlc_media_player_new(IntPtr instance);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_media_player_release(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_media_player_set_hwnd(IntPtr player, IntPtr window);
            [DllImport(Dll, CallingConvention = Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)]
            internal static extern void libvlc_video_set_crop_geometry(IntPtr player, string geometry);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_video_set_key_input(IntPtr player, uint enabled);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_video_set_mouse_input(IntPtr player, uint enabled);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern IntPtr libvlc_media_new_path(IntPtr instance, byte[] path);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_media_release(IntPtr media);
            [DllImport(Dll, CallingConvention = Cdecl, CharSet = CharSet.Ansi, ExactSpelling = true)]
            internal static extern void libvlc_media_add_option(IntPtr media, string option);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_media_player_set_pause(IntPtr player, int pause);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern int libvlc_media_player_is_seekable(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern long libvlc_media_player_get_length(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern long libvlc_media_player_get_time(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_media_player_set_time(IntPtr player, long time);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern int libvlc_media_player_set_rate(IntPtr player, float rate);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_media_player_set_media(IntPtr player, IntPtr media);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern int libvlc_media_player_play(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_media_player_stop(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern State libvlc_media_player_get_state(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern int libvlc_media_get_stats(IntPtr media, out MediaStats stats);
        }
    }
}
