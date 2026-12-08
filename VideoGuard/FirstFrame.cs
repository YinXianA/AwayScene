using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace VideoGuardApp
{
    internal static class FirstFrame
    {
        // A 4K source can require large decoder buffers even for a tiny preview.
        private static readonly SemaphoreSlim Decoder = new SemaphoreSlim(1, 1);
        private static readonly LinkedList<CachedFrame> Recent = new LinkedList<CachedFrame>();

        internal static async Task<BitmapSource> LoadAsync(string absolutePath, CancellationToken token)
        {
            await Decoder.WaitAsync(token).ConfigureAwait(false);
            try
            {
                return await Task.Run(() => Read(absolutePath, token), token).ConfigureAwait(false);
            }
            finally { Decoder.Release(); }
        }

        private static BitmapSource Read(string path, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            try
            {
                if (string.IsNullOrEmpty(path) || !Path.IsPathRooted(path) ||
                    !GuardSettings.IsSupportedFileName(Path.GetFileName(path)))
                    return null;
                var file = new FileInfo(path);
                // Allow a user to move or replace a video while loading the settings.
                using (var stream = new FileStream(file.FullName, FileMode.Open, FileAccess.Read,
                                                    FileShare.ReadWrite | FileShare.Delete))
                {
                    long length = stream.Length;
                    DateTime modified = file.LastWriteTimeUtc;
                    if (length == 0) return null;
                    for (var node = Recent.First; node != null; node = node.Next)
                    {
                        if (!string.Equals(node.Value.Path, file.FullName, StringComparison.OrdinalIgnoreCase))
                            continue;
                        Recent.Remove(node);
                        if (node.Value.Length == length && node.Value.Modified == modified)
                        {
                            Recent.AddFirst(node);
                            return node.Value.Image;
                        }
                        break;
                    }
                    BitmapSource image;
                    using (var capture = new Capture())
                        image = capture.Decode(file.FullName, token);
                    token.ThrowIfCancellationRequested();
                    file.Refresh();
                    if (image == null || !file.Exists || file.Length != length || file.LastWriteTimeUtc != modified)
                        return null;
                    Recent.AddFirst(new CachedFrame { Path = file.FullName, Length = length,
                                                      Modified = modified, Image = image });
                    if (Recent.Count > 32) Recent.RemoveLast();
                    return image;
                }
            }
            catch (IOException) { return null; }
            catch (UnauthorizedAccessException) { return null; }
            catch (ArgumentException) { return null; }
            catch (NotSupportedException) { return null; }
            catch (DllNotFoundException) { return null; }
            catch (EntryPointNotFoundException) { return null; }
            catch (BadImageFormatException) { return null; }
        }

        private sealed class CachedFrame
        {
            internal string Path;
            internal long Length;
            internal DateTime Modified;
            internal BitmapSource Image;
        }

        private sealed class Capture : IDisposable
        {
            private const int Edge = 384;
            private const int BufferSize = Edge * Edge * 4;
            private static readonly byte[] Rv32 = Encoding.ASCII.GetBytes("RV32");
            private readonly byte[] pixels = new byte[BufferSize];
            private readonly ManualResetEventSlim ready = new ManualResetEventSlim();
            private readonly object writeLock = new object();
            private readonly IntPtr allocation, aligned;
            private readonly Native.Format setup;
            private readonly Native.Lock takeBuffer;
            private readonly Native.Unlock finishBuffer;
            private int resultWidth, resultHeight, resultPitch;

            internal Capture()
            {
                setup = SetFormat;
                takeBuffer = Lock;
                finishBuffer = Unlock;
                allocation = Marshal.AllocHGlobal(BufferSize + 31);
                aligned = new IntPtr((allocation.ToInt64() + 31) & ~31L);
            }

            internal BitmapSource Decode(string path, CancellationToken token)
            {
                string[] options = { "--quiet", "--no-audio", "--no-spu", "--no-osd", "--no-video-title-show",
                                     "--no-drop-late-frames", "--no-skip-frames", "--avcodec-threads=1",
                                     "--no-sub-autodetect-file", "--no-disable-screensaver" };
                IntPtr instance = Native.libvlc_new(options.Length, options);
                if (instance == IntPtr.Zero) return null;
                IntPtr player = IntPtr.Zero, media = IntPtr.Zero;
                try
                {
                    token.ThrowIfCancellationRequested();
                    player = Native.libvlc_media_player_new(instance);
                    if (player == IntPtr.Zero) return null;
                    Native.libvlc_video_set_callbacks(player, takeBuffer, finishBuffer, IntPtr.Zero, IntPtr.Zero);
                    Native.libvlc_video_set_format_callbacks(player, setup, IntPtr.Zero);
                    media = Native.libvlc_media_new_path(instance, Encoding.UTF8.GetBytes(path + "\0"));
                    if (media == IntPtr.Zero) return null;
                    Native.libvlc_media_player_set_media(player, media);
                    if (Native.libvlc_media_player_play(player) != 0) return null;
                    var elapsed = Stopwatch.StartNew();
                    while (!ready.Wait(40, token))
                    {
                        int state = Native.libvlc_media_player_get_state(player);
                        if (state >= 5 || elapsed.Elapsed.TotalSeconds >= 8) return null;
                    }
                    token.ThrowIfCancellationRequested();
                    BitmapSource image = BitmapSource.Create(resultWidth, resultHeight, 96, 96,
                        PixelFormats.Bgr32, null, pixels, resultPitch);
                    // The format callback receives coded dimensions, including codec padding.
                    // Restore the visible aspect ratio after VLC has delivered the first picture.
                    uint visibleWidth, visibleHeight;
                    if (Native.libvlc_video_get_size(player, 0, out visibleWidth, out visibleHeight) == 0 &&
                        visibleWidth > 0 && visibleHeight > 0)
                    {
                        if (resultWidth != resultHeight &&
                            (resultWidth > resultHeight) != (visibleWidth > visibleHeight))
                        {
                            uint previousWidth = visibleWidth;
                            visibleWidth = visibleHeight;
                            visibleHeight = previousWidth;
                        }
                        double scale = Math.Min(1.0, (double)Edge / Math.Max(visibleWidth, visibleHeight));
                        int width = Math.Max(1, (int)Math.Round(visibleWidth * scale));
                        int height = Math.Max(1, (int)Math.Round(visibleHeight * scale));
                        if (width != resultWidth || height != resultHeight)
                            image = new TransformedBitmap(image, new ScaleTransform((double)width / resultWidth,
                                                                                   (double)height / resultHeight));
                    }
                    image.Freeze();
                    return image;
                }
                finally
                {
                    // VLC 3 joins the input and video output threads synchronously here.
                    // The callbacks never call back into VLC or depend on the UI thread.
                    if (player != IntPtr.Zero)
                    {
                        Native.libvlc_media_player_stop(player);
                        Native.libvlc_media_player_release(player);
                    }
                    if (media != IntPtr.Zero) Native.libvlc_media_release(media);
                    Native.libvlc_release(instance);
                    GC.KeepAlive(this);
                }
            }

            private uint SetFormat(ref IntPtr format, IntPtr chroma, ref uint width, ref uint height,
                                   IntPtr pitches, IntPtr lines)
            {
                if (width == 0 || height == 0) return 0;
                double scale = Math.Min(1.0, (double)Edge / Math.Max(width, height));
                width = (uint)Math.Max(1, Math.Round(width * scale));
                height = (uint)Math.Max(1, Math.Round(height * scale));
                Marshal.Copy(Rv32, 0, chroma, Rv32.Length);
                Marshal.WriteInt32(pitches, AlignedPitch((int)width));
                Marshal.WriteInt32(lines, ((int)height + 31) & ~31);
                // The opaque cookie follows this particular output format into its callbacks.
                format = new IntPtr(((int)width << 16) | (int)height);
                return 1;
            }

            private static int AlignedPitch(int width) { return (width * 4 + 31) & ~31; }

            private IntPtr Lock(IntPtr format, IntPtr planes)
            {
                Monitor.Enter(writeLock);
                Marshal.WriteIntPtr(planes, aligned);
                return IntPtr.Zero;
            }

            private void Unlock(IntPtr format, IntPtr picture, IntPtr planes)
            {
                try
                {
                    if (ready.IsSet) return;
                    resultWidth = format.ToInt32() >> 16;
                    resultHeight = format.ToInt32() & 0xffff;
                    resultPitch = AlignedPitch(resultWidth);
                    Marshal.Copy(aligned, pixels, 0, resultPitch * resultHeight);
                    ready.Set();
                }
                finally { Monitor.Exit(writeLock); }
            }

            public void Dispose()
            {
                Marshal.FreeHGlobal(allocation);
                ready.Dispose();
            }
        }

        private static class Native
        {
            private const string Dll = "libvlc.dll";
            private const CallingConvention Cdecl = CallingConvention.Cdecl;
            [UnmanagedFunctionPointer(Cdecl)]
            internal delegate uint Format(ref IntPtr opaque, IntPtr chroma, ref uint width,
                                          ref uint height, IntPtr pitches, IntPtr lines);
            [UnmanagedFunctionPointer(Cdecl)] internal delegate IntPtr Lock(IntPtr opaque, IntPtr planes);
            [UnmanagedFunctionPointer(Cdecl)] internal delegate void Unlock(IntPtr opaque, IntPtr picture, IntPtr planes);

            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern IntPtr libvlc_new(int argc,
                [MarshalAs(UnmanagedType.LPArray, ArraySubType = UnmanagedType.LPStr, SizeParamIndex = 0)] string[] argv);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern void libvlc_release(IntPtr instance);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern IntPtr libvlc_media_player_new(IntPtr instance);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern void libvlc_media_player_release(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern IntPtr libvlc_media_new_path(IntPtr instance, byte[] utf8Path);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern void libvlc_media_release(IntPtr media);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern void libvlc_media_player_set_media(IntPtr player, IntPtr media);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern int libvlc_media_player_play(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern void libvlc_media_player_stop(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern int libvlc_media_player_get_state(IntPtr player);
            [DllImport(Dll, CallingConvention = Cdecl)] internal static extern int libvlc_video_get_size(IntPtr player, uint track, out uint width, out uint height);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_video_set_callbacks(IntPtr player, Lock takeBuffer, Unlock finishBuffer, IntPtr display, IntPtr opaque);
            [DllImport(Dll, CallingConvention = Cdecl)]
            internal static extern void libvlc_video_set_format_callbacks(IntPtr player, Format setup, IntPtr cleanup);
        }
    }
}
