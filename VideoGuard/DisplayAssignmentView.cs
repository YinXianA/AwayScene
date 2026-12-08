using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Linq;
using System.Threading;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;

namespace VideoGuardApp
{
    internal sealed class DisplayAssignmentView : IDisposable
    {
        private const string DragFormat = "VideoGuard.LocalClip";
        private static readonly Brush Accent = new SolidColorBrush(Color.FromRgb(171, 69, 112));
        private static readonly Brush Frame = new SolidColorBrush(Color.FromRgb(83, 73, 81));
        private readonly Grid ui;
        private readonly Canvas map;
        private readonly ComboBox monitorPick, sourcePick;
        private readonly ItemsControl library;
        private readonly ObservableCollection<SettingsRow> files;
        private readonly GuardSettings assignments;
        private readonly string playlist;
        private readonly List<MonitorCard> monitors = new List<MonitorCard>();
        private readonly Dictionary<string, SettingsRow> byFile = new Dictionary<string, SettingsRow>(StringComparer.OrdinalIgnoreCase);
        private MonitorCard current;
        private SettingsRow marked, dragRow;
        private Point dragStart;
        private CancellationTokenSource loading;
        private bool syncing, disposed, dragged;

        internal DisplayAssignmentView(Grid ui, string root, GuardSettings draft, ObservableCollection<SettingsRow> files)
        {
            this.ui = ui;
            this.files = files;
            assignments = new GuardSettings { Displays = draft.Displays };
            playlist = Path.Combine(root, "PlayList");
            map = Find<Canvas>("DisplayMap");
            map.SizeChanged += delegate { LayoutMap(); };
            monitorPick = Find<ComboBox>("MonitorPick");
            sourcePick = Find<ComboBox>("SourcePick");
            monitorPick.DisplayMemberPath = "Label";
            sourcePick.DisplayMemberPath = "Name";
            sourcePick.SelectedValuePath = "Value";
            monitorPick.SelectionChanged += delegate
            {
                if (!syncing && monitorPick.SelectedItem != null) SelectMonitor((MonitorCard)monitorPick.SelectedItem);
            };
            sourcePick.SelectionChanged += delegate
            {
                if (!syncing && current != null && sourcePick.SelectedItem != null)
                {
                    Mark(null);
                    Assign(current, ((SourceChoice)sourcePick.SelectedItem).Value);
                }
            };
            Find<Button>("ClearScreen").Click += delegate
            {
                if (current != null) { Mark(null); Assign(current, ""); }
            };

            library = Find<ItemsControl>("Library");
            library.ItemsSource = files;
            library.AddHandler(ButtonBase.ClickEvent, new RoutedEventHandler(delegate(object sender, RoutedEventArgs e)
            {
                var button = e.OriginalSource as Button;
                if (button == null) return;
                var row = button.DataContext as SettingsRow;
                if (dragged) { dragged = false; return; }
                if (row != null) Mark(row == marked ? null : row);
            }));
            library.PreviewMouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs e)
            {
                dragged = false;
                dragStart = e.GetPosition(library);
                var item = ItemsControl.ContainerFromElement(library, e.OriginalSource as DependencyObject) as FrameworkElement;
                dragRow = item == null ? null : item.DataContext as SettingsRow;
            };
            library.PreviewMouseMove += DragTile;
            library.PreviewMouseLeftButtonUp += delegate { dragRow = null; };
        }

        private T Find<T>(string name) where T : class { return (T)ui.FindName(name); }

        internal void CopyTo(GuardSettings destination)
        {
            destination.Displays = assignments.Displays;
        }

        internal void FilesChanged()
        {
            if (loading != null) loading.Cancel();
            Mark(null);
            byFile.Clear();
            foreach (SettingsRow row in files) byFile[row.FileName] = row;
            Find<TextBlock>("LibraryCount").Text = files.Count + " 个文件";
            Find<TextBlock>("LibraryEmpty").Visibility = files.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
            Find<TextBlock>("LibraryHint").Visibility = files.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
            UpdateSources();
            if (files.Count > 0)
            {
                loading = new CancellationTokenSource();
                LoadThumbnails(files.ToArray(), loading);
            }
        }

        private async void LoadThumbnails(SettingsRow[] snapshot, CancellationTokenSource work)
        {
            try
            {
                foreach (SettingsRow row in snapshot)
                {
                    if (work.IsCancellationRequested || disposed) return;
                    System.Windows.Media.Imaging.BitmapSource frame = null;
                    try { frame = await FirstFrame.LoadAsync(Path.Combine(playlist, row.FileName), work.Token).ConfigureAwait(false); }
                    catch (OperationCanceledException) { return; }
                    catch (Exception) { /* An unreadable clip keeps its filename and an unavailable preview. */ }
                    if (work.IsCancellationRequested || disposed) return;
                    await ui.Dispatcher.InvokeAsync(delegate
                    {
                        if (!disposed && loading == work && !work.IsCancellationRequested) row.SetThumbnail(frame);
                    }).Task.ConfigureAwait(false);
                }
            }
            finally
            {
                ui.Dispatcher.Invoke(new Action(delegate
                {
                    if (loading == work) loading = null;
                    work.Dispose();
                }));
            }
        }

        internal void RefreshDisplays()
        {
            if (disposed) return;
            List<DisplayInfo> screens = DisplayInfo.GetActive();
            string previous = current == null ? null : current.Info.Id;
            syncing = true;
            try
            {
                map.Children.Clear();
                monitors.Clear();
                foreach (DisplayInfo info in screens)
                {
                    var monitor = new MonitorCard(info);
                    AddTarget(monitor);
                    monitors.Add(monitor);
                }
                current = monitors.FirstOrDefault(m => String.Equals(m.Info.Id, previous, StringComparison.OrdinalIgnoreCase))
                    ?? monitors.FirstOrDefault(m => m.Info.IsPrimary) ?? monitors.FirstOrDefault();
                monitorPick.ItemsSource = monitors.ToArray();
                monitorPick.SelectedItem = current;
            }
            finally { syncing = false; }
            Find<TextBlock>("ScreenCount").Text = monitors.Count + " 台已连接";
            LayoutMap();
            UpdateSources();
        }

        private void AddTarget(MonitorCard monitor)
        {
            var target = new Button {
                Style = (Style)ui.FindResource("ButtonBase"), Content = monitor,
                ContentTemplate = (DataTemplate)ui.FindResource("MonitorFace"),
                Padding = new Thickness(4), Margin = new Thickness(3, 2, 3, 0), BorderThickness = new Thickness(3),
                HorizontalContentAlignment = HorizontalAlignment.Stretch, VerticalContentAlignment = VerticalAlignment.Stretch,
                Background = Frame, AllowDrop = true
            };
            monitor.Target = target;
            target.Click += delegate
            {
                if (marked == null) SelectMonitor(monitor);
                else Assign(monitor, marked.FileName);
            };
            target.KeyDown += delegate(object sender, KeyEventArgs e)
            {
                if (e.Key == Key.Delete) { Mark(null); Assign(monitor, ""); e.Handled = true; }
            };
            target.DragOver += delegate(object sender, DragEventArgs e)
            {
                string file = DraggedFile(e);
                e.Effects = file == null ? DragDropEffects.None : DragDropEffects.Copy;
                if (file != null) target.BorderBrush = Accent;
                e.Handled = true;
            };
            target.DragLeave += delegate { target.BorderBrush = current == monitor ? Accent : Frame; };
            target.Drop += delegate(object sender, DragEventArgs e)
            {
                string file = DraggedFile(e);
                if (file != null) { Mark(null); Assign(monitor, file); }
                e.Handled = true;
            };
            var stem = new Border {
                Background = Frame, Width = 9, Height = 7,
                HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Top
            };
            monitor.Foot = new Border {
                Background = Frame, Height = 3, CornerRadius = new CornerRadius(1.5),
                VerticalAlignment = VerticalAlignment.Bottom, HorizontalAlignment = HorizontalAlignment.Center
            };
            var housing = new Grid { ClipToBounds = true };
            housing.RowDefinitions.Add(new RowDefinition());
            housing.RowDefinitions.Add(new RowDefinition { Height = new GridLength(8) });
            housing.Children.Add(target);
            Grid.SetRow(stem, 1);
            Grid.SetRow(monitor.Foot, 1);
            housing.Children.Add(stem);
            housing.Children.Add(monitor.Foot);
            monitor.Housing = housing;
            map.Children.Add(housing);
        }

        private void LayoutMap()
        {
            if (monitors.Count == 0 || map.ActualWidth <= 0 || map.ActualHeight <= 0) return;
            var bounds = monitors[0].Info.Bounds;
            foreach (MonitorCard card in monitors)
                bounds = System.Drawing.Rectangle.Union(bounds, card.Info.Bounds);
            if (bounds.Width <= 0 || bounds.Height <= 0) return;
            double scale = Math.Min(Math.Max(1, map.ActualWidth - 14) / bounds.Width,
                                    Math.Max(1, map.ActualHeight - 10) / bounds.Height);
            double left = (map.ActualWidth - bounds.Width * scale) / 2;
            double top = (map.ActualHeight - bounds.Height * scale) / 2;
            foreach (MonitorCard card in monitors)
            {
                var area = card.Info.Bounds;
                card.Housing.Width = Math.Max(1, area.Width * scale);
                card.Housing.Height = Math.Max(1, area.Height * scale);
                card.Foot.Width = Math.Min(58, card.Housing.Width * .23);
                Canvas.SetLeft(card.Housing, left + (area.Left - bounds.Left) * scale);
                Canvas.SetTop(card.Housing, top + (area.Top - bounds.Top) * scale);
                card.SetSize(card.Housing.Width, card.Housing.Height);
            }
        }

        private void SelectMonitor(MonitorCard monitor)
        {
            current = monitor;
            syncing = true;
            try { monitorPick.SelectedItem = monitor; }
            finally { syncing = false; }
            UpdateSources();
        }

        private void Assign(MonitorCard monitor, string file)
        {
            assignments.Displays[monitor.Info.Id] = file;
            SelectMonitor(monitor);
        }

        internal void UpdateSources()
        {
            foreach (MonitorCard monitor in monitors)
            {
                string file = assignments.GetSource(monitor.Info.Id, monitor.Info.IsPrimary) ?? "";
                bool list = file == GuardSettings.PlaylistSource;
                SettingsRow preview;
                byFile.TryGetValue(file, out preview);
                if (list) preview = files.FirstOrDefault();
                string title = list ? "播放列表" : file.Length == 0 ? "黑屏" :
                    preview == null ? "文件缺失 · " + file : file;
                monitor.SetSource(title, preview);
                monitor.Target.BorderBrush = monitor == current ? Accent : Frame;
                monitor.Target.ToolTip = monitor.Label + "  ·  " + title;
                AutomationProperties.SetName(monitor.Target, monitor.Label + "，" + title);
            }
            syncing = true;
            try
            {
                string assigned = current == null ? "" : assignments.GetSource(current.Info.Id, current.Info.IsPrimary) ?? "";
                var choices = new List<SourceChoice> { new SourceChoice("", "黑屏"), new SourceChoice(GuardSettings.PlaylistSource, "播放列表") };
                foreach (SettingsRow row in files) choices.Add(new SourceChoice(row.FileName, row.FileName));
                var selected = choices.FirstOrDefault(c => String.Equals(c.Value, assigned, StringComparison.OrdinalIgnoreCase));
                if (selected == null) { selected = new SourceChoice(assigned, "文件缺失 · " + assigned); choices.Add(selected); }
                sourcePick.ItemsSource = choices;
                sourcePick.SelectedItem = selected;
                sourcePick.IsEnabled = current != null;
                Find<Button>("ClearScreen").IsEnabled = current != null && !String.IsNullOrEmpty(assigned);
            }
            finally { syncing = false; }
        }

        private void Mark(SettingsRow row)
        {
            if (marked != null) marked.SetSelected(false);
            marked = row;
            if (row != null)
            {
                row.SetSelected(true);
                Find<ScrollViewer>("Scroller").ScrollToTop();
            }
            Find<TextBlock>("LibraryHint").Text = row == null ? "拖到上方显示器，或先选视频、再点显示器。"
                : "已选 " + row.FileName + "。点击显示器分配，再点视频可取消选择。";
        }

        private void DragTile(object sender, MouseEventArgs e)
        {
            if (dragRow == null || e.LeftButton != MouseButtonState.Pressed) return;
            Point here = e.GetPosition(library);
            if (Math.Abs(here.X - dragStart.X) < SystemParameters.MinimumHorizontalDragDistance &&
                Math.Abs(here.Y - dragStart.Y) < SystemParameters.MinimumVerticalDragDistance) return;
            var row = dragRow;
            dragRow = null;
            dragged = true;
            Mark(null);
            Find<ScrollViewer>("Scroller").ScrollToTop();
            var data = new DataObject();
            data.SetData(DragFormat, row.FileName, false);
            DragDrop.DoDragDrop(library, data, DragDropEffects.Copy);
            // WPF may deliver a final button click after a drag. Release the
            // suppression before the next keyboard gesture if no click follows.
            library.Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Background,
                new Action(delegate { dragged = false; }));
            e.Handled = true;
        }

        private string DraggedFile(DragEventArgs e)
        {
            if (!e.Data.GetDataPresent(DragFormat, false)) return null;
            string file = e.Data.GetData(DragFormat, false) as string;
            return file != null && byFile.ContainsKey(file) ? file : null;
        }

        public void Dispose()
        {
            disposed = true;
            if (loading != null) loading.Cancel();
        }

        private sealed class SourceChoice
        {
            internal SourceChoice(string value, string name) { Value = value; Name = name; }
            public string Value { get; private set; }
            public string Name { get; private set; }
        }

        private sealed class MonitorCard : INotifyPropertyChanged
        {
            internal readonly DisplayInfo Info;
            internal Grid Housing;
            internal Border Foot;
            internal Button Target;
            internal MonitorCard(DisplayInfo info) { Info = info; }
            public string Label { get { return Info.Number + " · " + Info.Name + (Info.IsPrimary ? "（主屏）" : ""); } }
            public string Badge { get; private set; }
            public string SourceTitle { get; private set; }
            public SettingsRow Preview { get; private set; }
            public Visibility Details { get; private set; }
            public event PropertyChangedEventHandler PropertyChanged;
            internal void SetSize(double width, double height)
            {
                Badge = Info.Number + (Info.IsPrimary && width >= 73 ? "  主屏" : "");
                Details = width >= 62 && height >= 49 ? Visibility.Visible : Visibility.Collapsed;
                Notify();
            }
            internal void SetSource(string title, SettingsRow row)
            {
                SourceTitle = title;
                Preview = row;
                Notify();
            }
            private void Notify()
            {
                var handler = PropertyChanged;
                if (handler != null) handler(this, new PropertyChangedEventArgs(String.Empty));
            }
        }
    }
}
