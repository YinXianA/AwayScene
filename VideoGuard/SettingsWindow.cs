using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Forms.Integration;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Threading;

namespace VideoGuardApp
{
    internal sealed class SettingsWindow : Window
    {
        private readonly string root;
        private readonly Func<GuardSettings, string> apply;
        private readonly Grid surface;
        private readonly ObservableCollection<SettingsRow> rows = new ObservableCollection<SettingsRow>();
        private readonly Button capture;
        private readonly TextBlock hint, feedback;
        private readonly RadioButton shuffle;
        private readonly DisplayAssignmentView displays;
        private readonly DispatcherTimer topologyTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) };
        private HwndSource nativeWindow;
        private string shortcut;
        internal bool IsRecordingShortcut { get; private set; }

        internal SettingsWindow(string root, GuardSettings draft, Func<GuardSettings, string> apply)
        {
            this.root = root;
            this.apply = apply;
            Title = "VideoGuard 设置";
            Background = Brushes.White;
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
            Rect work = SystemParameters.WorkArea;
            MinWidth = Math.Min(460, work.Width);
            MinHeight = Math.Min(330, work.Height);
            Width = Math.Min(944, work.Width);
            Height = Math.Min(692, work.Height);
            using (Stream stream = Resource("VideoGuard.Settings.xaml"))
                surface = (Grid)XamlReader.Load(stream);
            Content = surface;

            capture = Find<Button>("Capture");
            feedback = Find<TextBlock>("Feedback");
            hint = Find<TextBlock>("KeyHint");
            shuffle = Find<RadioButton>("Shuffle");
            Find<ItemsControl>("Rows").ItemsSource = rows;
            Find<ItemsControl>("Rows").AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(MoveRow));
            Find<RadioButton>("InOrder").IsChecked = !draft.Shuffle;
            shuffle.IsChecked = draft.Shuffle;
            shortcut = draft.Shortcut;
            EndCapture();
            displays = new DisplayAssignmentView(surface, root, draft, rows);
            SetRows(draft.Clips);
            ShowPage("Display");
            foreach (string name in new[] { "Display", "List", "Key" })
            {
                string page = name;
                Find<Button>(page + "Nav").Click += delegate { ShowPage(page); };
            }
            Find<Button>("OpenFolder").Click += delegate { OpenFolder(); };
            Find<Button>("LibraryFolder").Click += delegate { OpenFolder(); };
            Find<Button>("Refresh").Click += delegate { RefreshFiles(); };
            Find<Button>("DisplayRefresh").Click += delegate { RefreshFiles(); };
            Find<Button>("Cancel").Click += delegate { Close(); };
            Find<Button>("Save").Click += delegate { Save(); };
            capture.Click += delegate
            {
                if (IsRecordingShortcut) { EndCapture(); return; }
                SetFeedback(null);
                IsRecordingShortcut = true;
                capture.Content = "请按组合键…";
                hint.Text = "按 Esc 取消录入";
                capture.Focus();
            };
            capture.LostKeyboardFocus += delegate { EndCapture(); };
            Deactivated += delegate { EndCapture(); };
            PreviewKeyDown += HandleKey;
            SizeChanged += delegate { AdaptWidth(); };
            Find<ScrollViewer>("LibraryScroll").LayoutUpdated += delegate { SizeLibrary(); };
            SourceInitialized += delegate
            {
                nativeWindow = HwndSource.FromHwnd(new WindowInteropHelper(this).Handle);
                if (nativeWindow != null) nativeWindow.AddHook(WatchDisplays);
            };
            topologyTimer.Tick += delegate { topologyTimer.Stop(); displays.RefreshDisplays(); };
            Closed += delegate
            {
                topologyTimer.Stop();
                displays.Dispose();
                if (nativeWindow != null) nativeWindow.RemoveHook(WatchDisplays);
            };
            Loaded += delegate
            {
                AdaptWidth();
                displays.RefreshDisplays();
                AnimatePage();
            };
            ElementHost.EnableModelessKeyboardInterop(this);
        }

        private static Stream Resource(string name)
        {
            return typeof(SettingsWindow).Assembly.GetManifestResourceStream(name);
        }

        private T Find<T>(string name) where T : class
        {
            return (T)surface.FindName(name);
        }

        private void AdaptWidth()
        {
            bool compact = surface.ActualWidth < 610;
            Find<TextBlock>("BrandName").Visibility = compact ? Visibility.Collapsed : Visibility.Visible;
            Find<StackPanel>("Editor").Margin = new Thickness(compact ? 13 : 28, compact ? 13 : 20, compact ? 13 : 28, 20);
            Find<Canvas>("DisplayMap").Height = compact ? 164 : 208;
        }

        private void SizeLibrary()
        {
            var library = Find<ScrollViewer>("LibraryScroll");
            if (!library.IsVisible) return;
            var scroller = Find<ScrollViewer>("Scroller");
            var editor = Find<StackPanel>("Editor");
            double top = library.TranslatePoint(new Point(0, 0), editor).Y;
            double available = Math.Floor(scroller.ViewportHeight - editor.Margin.Top - top - editor.Margin.Bottom);
            // On short windows use the page's scrollbar. Starting a drag there
            // scrolls the monitor targets into view. At normal sizes the map stays put.
            double limit = available >= 105 ? available : Double.PositiveInfinity;
            if (library.MaxHeight != limit) library.MaxHeight = limit;
        }

        private IntPtr WatchDisplays(IntPtr hwnd, int message, IntPtr param, IntPtr data, ref bool handled)
        {
            if (message == 0x007E || (message == 0x0219 && param.ToInt64() == 7))
            {
                topologyTimer.Stop();
                topologyTimer.Start();
            }
            return IntPtr.Zero;
        }

        private void ShowPage(string page)
        {
            foreach (string name in new[] { "Display", "List", "Key" })
            {
                bool selected = name == page;
                Find<StackPanel>(name + "Page").Visibility = selected ? Visibility.Visible : Visibility.Collapsed;
                var button = Find<Button>(name + "Nav");
                button.Background = selected ? (Brush)surface.FindResource("NavSelected") : Brushes.White;
                button.FontWeight = selected ? FontWeights.SemiBold : FontWeights.Normal;
            }
            Find<ScrollViewer>("Scroller").ScrollToTop();
            if (IsLoaded) AnimatePage();
        }

        private void AnimatePage()
        {
            var slide = new TranslateTransform();
            Find<StackPanel>("Editor").RenderTransform = slide;
            slide.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(6, 0, TimeSpan.FromMilliseconds(160)) {
                EasingFunction = new QuadraticEase { EasingMode = EasingMode.EaseOut }, FillBehavior = FillBehavior.Stop
            });
        }

        private void SetRows(IEnumerable<ClipSettings> files)
        {
            rows.Clear();
            foreach (ClipSettings file in files) rows.Add(new SettingsRow(file));
            Renumber();
            Find<TextBlock>("FileCount").Text = rows.Count + " 个视频";
            Find<TextBlock>("Empty").Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            displays.FilesChanged();
        }

        private void MoveRow(object sender, RoutedEventArgs e)
        {
            var button = e.OriginalSource as Button;
            if (button == null) return;
            var row = button.DataContext as SettingsRow;
            string command = button.Tag as string;
            if (row == null || (command != "Up" && command != "Down")) return;
            int index = rows.IndexOf(row);
            int next = index + (command == "Up" ? -1 : 1);
            if (index < 0 || next < 0 || next >= rows.Count) return;
            rows.Move(index, next);
            Find<RadioButton>("InOrder").IsChecked = true;
            Renumber();
            displays.UpdateSources();
            SetFeedback(null);
            e.Handled = true;
        }

        private void Renumber()
        {
            for (int i = 0; i < rows.Count; i++) rows[i].SetOrder(i, rows.Count);
        }

        private void SetFeedback(string message)
        {
            feedback.Text = message ?? "";
            feedback.ToolTip = message;
            feedback.Visibility = String.IsNullOrEmpty(message) ? Visibility.Collapsed : Visibility.Visible;
        }

        private void EndCapture()
        {
            IsRecordingShortcut = false;
            capture.Content = shortcut.Replace("+", " + ");
            hint.Text = "开始播放视频";
        }

        private void HandleKey(object sender, KeyEventArgs e)
        {
            Key key = e.Key == Key.System ? e.SystemKey : e.Key;
            if (!IsRecordingShortcut)
            {
                if (key == Key.Escape) { e.Handled = true; Close(); }
                else if (key == Key.S && Keyboard.Modifiers == ModifierKeys.Control) { e.Handled = true; Save(); }
                return;
            }
            if (key == Key.Tab && Keyboard.Modifiers == ModifierKeys.None) { EndCapture(); return; }
            e.Handled = true;
            if (key == Key.Escape) { EndCapture(); SetFeedback(null); return; }
            if (key == Key.LeftCtrl || key == Key.RightCtrl || key == Key.LeftAlt || key == Key.RightAlt ||
                key == Key.LeftShift || key == Key.RightShift || key == Key.LWin || key == Key.RWin)
                return;

            ModifierKeys mods = Keyboard.Modifiers;
            string last = null;
            if (key >= Key.A && key <= Key.Z) last = key.ToString();
            else if (key >= Key.D0 && key <= Key.D9) last = ((int)key - (int)Key.D0).ToString(CultureInfo.InvariantCulture);
            else if (key >= Key.F1 && key <= Key.F24 && key != Key.F12) last = key.ToString();
            if (last == null || mods == ModifierKeys.None || (mods & ModifierKeys.Windows) != 0)
            {
                SetFeedback("请按 Ctrl、Alt 或 Shift 加字母、数字或功能键。F12 由系统保留。");
                return;
            }
            var parts = new List<string>();
            if ((mods & ModifierKeys.Control) != 0) parts.Add("Ctrl");
            if ((mods & ModifierKeys.Alt) != 0) parts.Add("Alt");
            if ((mods & ModifierKeys.Shift) != 0) parts.Add("Shift");
            parts.Add(last);
            shortcut = String.Join("+", parts.ToArray());
            EndCapture();
            SetFeedback(null);
        }

        private GuardSettings ReadDraft()
        {
            var result = new GuardSettings {
                Shortcut = shortcut, Shuffle = shuffle.IsChecked == true
            };
            displays.CopyTo(result);
            foreach (SettingsRow row in rows)
            {
                int plays;
                if (!int.TryParse(row.Plays, NumberStyles.Integer, CultureInfo.InvariantCulture, out plays) ||
                    plays < ClipSettings.MinPlays || plays > ClipSettings.MaxPlays)
                {
                    ShowRowError(row, "次数须为 1–99 的整数。");
                    return null;
                }
                double rate;
                if ((!double.TryParse(row.Rate, NumberStyles.Float, CultureInfo.InvariantCulture, out rate) &&
                     !double.TryParse(row.Rate, NumberStyles.Float, CultureInfo.CurrentCulture, out rate)) ||
                    double.IsNaN(rate) || double.IsInfinity(rate) || rate < ClipSettings.MinRate || rate > ClipSettings.MaxRate)
                {
                    ShowRowError(row, "倍速须在 0.25–4 之间。");
                    return null;
                }
                result.Clips.Add(new ClipSettings { FileName = row.FileName, Plays = plays, Rate = rate });
            }
            return result;
        }

        private void ShowRowError(SettingsRow row, string error)
        {
            ShowPage("List");
            SetFeedback("第 " + row.Order + " 项的" + error);
            var container = Find<ItemsControl>("Rows").ItemContainerGenerator.ContainerFromItem(row) as FrameworkElement;
            if (container != null) container.BringIntoView();
        }

        private void RefreshFiles()
        {
            displays.RefreshDisplays();
            GuardSettings draft = ReadDraft();
            if (draft == null) return;
            try { SetRows(GuardSettings.Scan(root, draft).Clips); SetFeedback(null); }
            catch (IOException ex) { SetFeedback(ex.Message); }
            catch (UnauthorizedAccessException ex) { SetFeedback(ex.Message); }
        }

        private void OpenFolder()
        {
            try
            {
                string folder = Path.Combine(root, "PlayList");
                Directory.CreateDirectory(folder);
                Process.Start(new ProcessStartInfo { FileName = folder, UseShellExecute = true });
            }
            catch (IOException ex) { SetFeedback(ex.Message); }
            catch (UnauthorizedAccessException ex) { SetFeedback(ex.Message); }
            catch (Win32Exception ex) { SetFeedback(ex.Message); }
        }

        private void Save()
        {
            GuardSettings draft = ReadDraft();
            if (draft == null) return;
            string error = apply(draft);
            if (!String.IsNullOrEmpty(error)) { SetFeedback(error); return; }
            Close();
        }
    }

    internal sealed class SettingsRow : INotifyPropertyChanged
    {
        public string FileName { get; private set; }
        public string Plays { get; set; }
        public string Rate { get; set; }
        public string Order { get; private set; }
        public bool CanUp { get; private set; }
        public bool CanDown { get; private set; }
        public BitmapSource Thumbnail { get; private set; }
        public string PreviewStatus { get; private set; }
        public bool Selected { get; private set; }
        public event PropertyChangedEventHandler PropertyChanged;

        internal SettingsRow(ClipSettings clip)
        {
            FileName = clip.FileName;
            Plays = clip.Plays.ToString(CultureInfo.InvariantCulture);
            Rate = clip.Rate.ToString("G", CultureInfo.InvariantCulture);
            PreviewStatus = "读取首帧…";
        }

        internal void SetThumbnail(BitmapSource frame)
        {
            Thumbnail = frame;
            PreviewStatus = frame == null ? "预览不可用" : "";
            Notify();
        }

        internal void SetSelected(bool selected)
        {
            Selected = selected;
            Notify();
        }

        internal void SetOrder(int index, int count)
        {
            Order = (index + 1).ToString("00", CultureInfo.InvariantCulture);
            CanUp = index > 0;
            CanDown = index + 1 < count;
            Notify();
        }

        private void Notify()
        {
            var notify = PropertyChanged;
            if (notify != null) notify(this, new PropertyChangedEventArgs(String.Empty));
        }
    }
}
