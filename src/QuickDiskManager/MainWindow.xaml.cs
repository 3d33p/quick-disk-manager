using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Reflection;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;
using System.Windows.Threading;
using QuickDiskManager.Storage;
using QuickDiskManager.UI;

namespace QuickDiskManager
{
    public partial class MainWindow : Window
    {
        readonly StorageService _svc = new StorageService();
        readonly ObservableCollection<PendingOp> _ops = new ObservableCollection<PendingOp>();
        List<DiskInfo> _real = new List<DiskInfo>();
        List<DiskInfo> _preview = new List<DiskInfo>();
        bool _busy;
        int _maintenance;      // error scans / optimizations running in the background
        bool _rebinding;
        UpdateInfo _update;
        ContextMenu _partMenu;
        ContextMenu _diskMenu;
        readonly DispatcherTimer _autoRefresh = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };

        static readonly string[] FileSystems = { "NTFS", "exFAT", "FAT32", "ReFS" };
        const string NoFormat = "(don't format)";
        const string NoLetter = "(none)";

        public MainWindow()
        {
            InitializeComponent();
            ThemeManager.Attach(this);

            // Open larger by default, but never bigger than the screen it starts on.
            var area = SystemParameters.WorkArea;
            Width = Math.Min(Width, area.Width * 0.95);
            Height = Math.Min(Height, area.Height * 0.95);
            ThemeManager.Changed += DrawMap;

            var v = Assembly.GetExecutingAssembly().GetName().Version;
            Title = $"Quick Disk Manager {v.Major}.{v.Minor}.{v.Build}";

            OpsList.ItemsSource = _ops;
            _ops.CollectionChanged += (s, e) => UpdatePendingPanel();
            UpdatePendingPanel();

            BuildMenus();
            PartGrid.PreviewMouseRightButtonDown += (s, e) => SelectRowUnderMouse(PartGrid, e);
            DiskGrid.PreviewMouseRightButtonDown += (s, e) => SelectRowUnderMouse(DiskGrid, e);
            DiskGrid.MouseDoubleClick += (s, e) => { if (BtnDetails.IsEnabled) Details_Click(s, e); };

            // Refresh by itself when drives are plugged in, removed, or mounted.
            _autoRefresh.Tick += async (s, e) => await AutoRefreshAsync();
            SourceInitialized += (s, e) => HwndSource.FromHwnd(new WindowInteropHelper(this).Handle)?.AddHook(WndProc);

            Loaded += async (s, e) =>
            {
                await ReloadAsync("Reading disks...");
                _update = await UpdateChecker.CheckAsync();
                if (_update != null)
                {
                    UpdateText.Text = $"{_update.Tag} available";
                    UpdateLink.ToolTip = $"You have {UpdateChecker.CurrentVersion}. Open the release page to download {_update.Tag}.";
                    UpdateLink.Visibility = Visibility.Visible;
                }
            };
            PreviewKeyDown += OnShortcut;
        }

        // ------------------------------------------------------------------ shortcuts & menus

        static void Fire(Button b, RoutedEventHandler handler)
        {
            if (b.IsEnabled) handler(b, new RoutedEventArgs());
        }

        void OnShortcut(object sender, KeyEventArgs e)
        {
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            switch (e.Key)
            {
                case Key.F5: if (!_busy) _ = ReloadAsync("Reading disks..."); break;
                case Key.F2: Fire(BtnLabel, Label_Click); break;
                case Key.Delete: Fire(BtnDelete, Delete_Click); break;
                case Key.Enter when ctrl: Fire(BtnApply, Apply_Click); break;
                case Key.Enter: Fire(BtnOpen, Open_Click); break;
                case Key.S when ctrl: Fire(BtnApply, Apply_Click); break;
                case Key.Z when ctrl: Fire(BtnUndo, Undo_Click); break;
                case Key.N when ctrl: Fire(BtnNew, New_Click); break;
                case Key.I when ctrl: Fire(BtnDetails, Details_Click); break;
                default: return;
            }
            e.Handled = true;
        }

        static MenuItem Item(string header, string gesture, Button mirror, RoutedEventHandler handler)
        {
            var mi = new MenuItem { Header = header, InputGestureText = gesture ?? "", Tag = mirror };
            mi.Click += handler;
            return mi;
        }

        void BuildMenus()
        {
            _partMenu = new ContextMenu();
            foreach (var item in new object[]
            {
                Item("Open", "Enter", BtnOpen, Open_Click),
                new Separator(),
                Item("Change letter...", null, BtnLetter, Letter_Click),
                Item("Remove letter", null, BtnNoLetter, NoLetter_Click),
                Item("Rename...", "F2", BtnLabel, Label_Click),
                Item("Shrink / Extend...", null, BtnResize, Resize_Click),
                Item("Format...", null, BtnFormat, Format_Click),
                Item("Check for errors", null, BtnCheck, Check_Click),
                Item("Optimize", null, BtnOptimize, Optimize_Click),
                new Separator(),
                Item("New partition...", "Ctrl+N", BtnNew, New_Click),
                Item("Delete partition", "Del", BtnDelete, Delete_Click),
            }) _partMenu.Items.Add(item);
            _partMenu.Opened += (s, e) => SyncMenu(_partMenu);
            PartGrid.ContextMenu = _partMenu;

            _diskMenu = new ContextMenu();
            foreach (var item in new object[]
            {
                Item("Details & health", "Ctrl+I", BtnDetails, Details_Click),
                new Separator(),
                Item("Initialize disk...", null, BtnInit, Init_Click),
                Item("Clean disk...", null, BtnClean, Clean_Click),
                Item("Convert...", null, BtnConvert, Convert_Click),
                Item("Eject", null, BtnEject, Eject_Click),
                Item("Take offline", null, BtnOnline, Online_Click),
                new Separator(),
                Item("Refresh", "F5", BtnRefresh, Refresh_Click),
            }) _diskMenu.Items.Add(item);
            _diskMenu.Opened += (s, e) => SyncMenu(_diskMenu);
            DiskGrid.ContextMenu = _diskMenu;
        }

        /// <summary>Menu items mirror their buttons: same enabled state, same label.</summary>
        static void SyncMenu(ContextMenu menu)
        {
            foreach (var mi in menu.Items.OfType<MenuItem>())
            {
                if (mi.Tag is Button b)
                {
                    mi.IsEnabled = b.IsEnabled;
                    if (b.Name == "BtnOnline" || b.Name == "BtnConvert") mi.Header = b.Content;
                }
            }
        }

        /// <summary>Right-clicking a row selects it first, so the menu acts on what's under the mouse.</summary>
        static void SelectRowUnderMouse(DataGrid grid, MouseButtonEventArgs e)
        {
            var dep = e.OriginalSource as DependencyObject;
            while (dep != null && !(dep is DataGridRow))
                dep = dep is Visual || dep is System.Windows.Media.Media3D.Visual3D ? VisualTreeHelper.GetParent(dep) : LogicalTreeHelper.GetParent(dep);
            if (dep is DataGridRow row) grid.SelectedItem = row.Item;
        }

        // ------------------------------------------------------------------ auto refresh

        const int WM_DEVICECHANGE = 0x0219;
        const int DBT_DEVNODES_CHANGED = 0x0007;
        const int DBT_DEVICEARRIVAL = 0x8000;
        const int DBT_DEVICEREMOVECOMPLETE = 0x8004;

        IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
        {
            if (msg == WM_DEVICECHANGE)
            {
                int ev = wParam.ToInt32();
                if (ev == DBT_DEVICEARRIVAL || ev == DBT_DEVICEREMOVECOMPLETE || ev == DBT_DEVNODES_CHANGED)
                {
                    _autoRefresh.Stop();   // debounce: one refresh after things settle
                    _autoRefresh.Start();
                }
            }
            return IntPtr.Zero;
        }

        static string Signature(IEnumerable<DiskInfo> disks) => string.Join(";", disks.Select(d =>
            $"{d.Number}|{d.Model}|{d.Size}|{d.Style}|{d.IsOffline}|{d.IsReadOnly}|" +
            string.Join(",", d.Segments.Select(s => $"{s.Offset}:{s.Size}:{s.Letter}:{s.Label}:{s.FileSystem}"))));

        async Task AutoRefreshAsync()
        {
            _autoRefresh.Stop();
            // Never disturb an action in progress or an open dialog; try again shortly.
            if (_busy || _maintenance > 0 || OwnedWindows.Count > 0 || (_partMenu?.IsOpen ?? false) || (_diskMenu?.IsOpen ?? false))
            {
                _autoRefresh.Start();
                return;
            }
            List<DiskInfo> fresh;
            try { fresh = await Task.Run(() => _svc.ReadAll()); }
            catch { return; }
            if (_busy || _maintenance > 0 || OwnedWindows.Count > 0) { _autoRefresh.Start(); return; }
            if (Signature(fresh) == Signature(_real)) return;
            _real = fresh;
            RebuildPreview();
            SetStatus($"Drives changed - list updated at {DateTime.Now:HH:mm:ss}.");
        }

        DiskInfo SelDisk => DiskGrid.SelectedItem as DiskInfo;
        Segment SelSeg => PartGrid.SelectedItem as Segment;

        // ------------------------------------------------------------------ status / busy

        void SetStatus(string text) => StatusText.Text = text;

        void SetBusy(bool busy, string text = null)
        {
            _busy = busy;
            Busy.Visibility = busy || _maintenance > 0 ? Visibility.Visible : Visibility.Hidden;
            if (text != null) SetStatus(text);
            UpdateButtons();
            UpdatePendingPanel();
        }

        // ------------------------------------------------------------------ loading

        async Task ReloadAsync(string message, string doneMessage = null)
        {
            SetBusy(true, message);
            var sw = Stopwatch.StartNew();
            try
            {
                _real = await Task.Run(() => _svc.ReadAll());
            }
            catch (Exception ex)
            {
                SetBusy(false, "Could not read disks: " + ex.Message);
                if (!Elevation.IsAdmin && Elevation.IsAccessDenied(ex) &&
                    Dialogs.Confirm(this, "Administrator rights needed",
                        "Windows only lets administrators read disk details on this PC.\n\nRestart Quick Disk Manager as administrator? " +
                        "(While it runs as administrator, other apps' hotkeys like Print Screen tools don't work when it has focus.)",
                        "Restart as administrator"))
                {
                    if (Elevation.RestartAsAdmin()) Application.Current.Shutdown();
                }
                return;
            }
            SetBusy(false, doneMessage ?? $"{_real.Count} disks read in {sw.Elapsed.TotalSeconds:0.0} s");
            RebuildPreview();
        }

        /// <summary>Real layout + queued operations = what the user sees.</summary>
        void RebuildPreview(int? selectDisk = null, long? selectOffset = null)
        {
            int? keepDisk = selectDisk ?? SelDisk?.Number;
            long? keepOffset = selectOffset ?? SelSeg?.Offset;

            var preview = _real.Select(d => d.Clone()).ToList();
            var dropped = new List<PendingOp>();
            foreach (var op in _ops.ToList())
            {
                var disk = preview.FirstOrDefault(d => d.Number == op.DiskNumber);
                try
                {
                    if (disk == null) throw new InvalidOperationException("disk not found");
                    op.Apply(disk);
                    disk.HasPending = true;
                }
                catch
                {
                    dropped.Add(op);
                }
            }
            if (dropped.Count > 0)
            {
                foreach (var op in dropped) _ops.Remove(op);
                Dialogs.Info(this, "Some changes were removed",
                    "These queued changes no longer fit the current disk layout and were removed:\n\n" +
                    string.Join("\n", dropped.Select(o => "• " + o.Description)));
            }
            _preview = preview;

            _rebinding = true;
            DiskGrid.ItemsSource = _preview;
            var sel = _preview.FirstOrDefault(d => d.Number == keepDisk)
                      ?? _preview.FirstOrDefault(d => d.IsBoot)
                      ?? _preview.FirstOrDefault();
            DiskGrid.SelectedItem = sel;
            _rebinding = false;
            ShowDisk(keepOffset);
        }

        void ShowDisk(long? selectOffset = null)
        {
            var disk = SelDisk;
            _rebinding = true;
            PartGrid.ItemsSource = disk?.Segments;
            if (disk != null && disk.Segments.Count > 0)
            {
                PartGrid.SelectedItem = disk.Segments.FirstOrDefault(s => s.Offset == selectOffset)
                                        ?? disk.Segments.FirstOrDefault(s => s.Letter.HasValue)
                                        ?? disk.Segments[0];
            }
            _rebinding = false;
            MapTitle.Text = disk?.Title ?? "Select a disk";
            DrawMap();
            UpdateButtons();
        }

        void DiskGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (!_rebinding) ShowDisk();
        }

        void PartGrid_SelectionChanged(object sender, SelectionChangedEventArgs e)
        {
            if (_rebinding) return;
            DrawMap();
            UpdateButtons();
        }

        void PartGrid_MouseDoubleClick(object sender, MouseButtonEventArgs e) => Open_Click(sender, e);

        // ------------------------------------------------------------------ disk map

        Brush Res(string key) => (Brush)FindResource(key);

        Brush SegBrush(Segment s)
        {
            switch (s.Kind)
            {
                case SegmentKind.Data: return Res("SegData");
                case SegmentKind.System: return Res("SegSystem");
                case SegmentKind.Recovery: return Res("SegRecovery");
                case SegmentKind.Reserved: return Res("SegReserved");
                case SegmentKind.Foreign: return Res("SegForeign");
                default: return Res("SegFree");
            }
        }

        void DrawMap()
        {
            MapGrid.Children.Clear();
            MapGrid.ColumnDefinitions.Clear();
            var disk = SelDisk;
            if (disk == null || disk.Segments.Count == 0) return;

            double total = disk.Segments.Sum(s => (double)s.Size);
            var selected = SelSeg;
            int col = 0;
            foreach (var seg in disk.Segments)
            {
                MapGrid.ColumnDefinitions.Add(new ColumnDefinition
                {
                    Width = new GridLength(Math.Max(seg.Size / total, 0.07), GridUnitType.Star)
                });

                bool isSel = ReferenceEquals(seg, selected);
                var cell = new Grid { Margin = new Thickness(0, 0, 4, 0), Cursor = Cursors.Hand, Tag = seg };
                var border = new Border
                {
                    CornerRadius = new CornerRadius(6),
                    Background = SegBrush(seg),
                    BorderThickness = new Thickness(seg.IsFree ? 1 : 0),
                    BorderBrush = seg.IsFree ? Res("SegFreeBorder") : Brushes.Transparent,
                };
                cell.Children.Add(border);

                var inner = new Grid();
                inner.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
                inner.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });

                var tb = new TextBlock
                {
                    Margin = new Thickness(9, 7, 6, 2),
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    Foreground = seg.IsFree ? Res("SegFreeText") : Res("SegText"),
                };
                tb.Inlines.Add(new Run(seg.DisplayName) { FontWeight = FontWeights.SemiBold });
                tb.Inlines.Add(new LineBreak());
                tb.Inlines.Add(new Run(seg.SizeText + (seg.HasFileSystem ? "  " + seg.FileSystem : "")));
                if (!string.IsNullOrEmpty(seg.PendingNote))
                {
                    tb.Inlines.Add(new LineBreak());
                    tb.Inlines.Add(new Run("• " + seg.PendingNote) { FontSize = 11 });
                }
                inner.Children.Add(tb);

                if (!seg.IsFree && seg.UsedFraction > 0)
                {
                    var bar = new Grid { Height = 5, Margin = new Thickness(9, 0, 9, 7) };
                    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(seg.UsedFraction + 0.0001, GridUnitType.Star) });
                    bar.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1 - seg.UsedFraction + 0.0001, GridUnitType.Star) });
                    var used = new Rectangle { Fill = seg.UsedFraction > 0.9 ? Brushes.OrangeRed : Brushes.White, RadiusX = 2, RadiusY = 2 };
                    var rest = new Rectangle { Fill = Brushes.White, Opacity = 0.3, RadiusX = 2, RadiusY = 2 };
                    Grid.SetColumn(rest, 1);
                    bar.Children.Add(used);
                    bar.Children.Add(rest);
                    Grid.SetRow(bar, 1);
                    inner.Children.Add(bar);
                }
                cell.Children.Add(inner);

                if (!string.IsNullOrEmpty(seg.PendingNote))
                {
                    cell.Children.Add(new Rectangle
                    {
                        Stroke = Res("Pending"), StrokeThickness = 2, StrokeDashArray = new DoubleCollection { 3, 2 },
                        RadiusX = 6, RadiusY = 6, IsHitTestVisible = false,
                    });
                }
                if (isSel)
                {
                    cell.Children.Add(new Border
                    {
                        CornerRadius = new CornerRadius(6), BorderThickness = new Thickness(3),
                        BorderBrush = Res("SelectionRing"), IsHitTestVisible = false,
                    });
                }

                var tip = $"{seg.DisplayName}\n{seg.TypeName}{(seg.HasFileSystem ? ", " + seg.FileSystem : "")}\n{seg.SizeText}";
                if (seg.FreeText.Length > 0) tip += "\nFree: " + seg.FreeText;
                if (seg.PendingNote.Length > 0) tip += "\nPending: " + seg.PendingNote;
                cell.ToolTip = tip;
                cell.MouseLeftButtonUp += (s, e) => PartGrid.SelectedItem = ((FrameworkElement)s).Tag;
                cell.MouseRightButtonUp += (s, e) =>
                {
                    e.Handled = true;
                    PartGrid.SelectedItem = ((FrameworkElement)s).Tag;   // redraws the map, so don't anchor to this cell
                    Dispatcher.BeginInvoke(new Action(() =>
                    {
                        _partMenu.PlacementTarget = MapGrid;
                        _partMenu.Placement = System.Windows.Controls.Primitives.PlacementMode.MousePoint;
                        _partMenu.IsOpen = true;
                    }), DispatcherPriority.Input);
                };

                Grid.SetColumn(cell, col++);
                MapGrid.Children.Add(cell);
            }
        }

        // ------------------------------------------------------------------ buttons

        void UpdateButtons()
        {
            var d = SelDisk;
            var p = SelSeg;
            bool ok = !_busy && _maintenance == 0 && d != null;
            bool editable = ok && !d.IsLocked;
            bool part = editable && p != null && !p.IsFree;
            bool data = part && p.Kind == SegmentKind.Data;

            BtnRefresh.IsEnabled = !_busy && _maintenance == 0;
            BtnOpen.IsEnabled = !_busy && d != null && p != null && p.Letter.HasValue && !p.IsPendingNew && p.HasFileSystem && string.IsNullOrEmpty(p.PendingNote);
            BtnLetter.IsEnabled = data;
            BtnNoLetter.IsEnabled = data && p.Letter.HasValue && !p.IsProtected;
            BtnLabel.IsEnabled = data && p.HasFileSystem;
            BtnResize.IsEnabled = data && !p.IsPendingNew && CanResize(p);
            BtnResize.ToolTip = data && !CanResize(p)
                ? $"Windows can only shrink or extend NTFS volumes (ReFS can only be extended). This one is {(p.HasFileSystem ? p.FileSystem : "not formatted")}."
                : null;
            BtnFormat.IsEnabled = data && !p.IsProtected;
            bool onDisk = data && !p.IsPendingNew && p.HasFileSystem && string.IsNullOrEmpty(p.PendingNote) && p.VolumePath != null;
            BtnCheck.IsEnabled = onDisk;
            BtnOptimize.IsEnabled = onDisk;
            BtnNew.IsEnabled = editable && p != null && p.IsFree && d.Style != "RAW";
            BtnDelete.IsEnabled = part && !p.IsProtected && !(p.IsPendingNew && p.Kind == SegmentKind.Reserved);
            BtnInit.IsEnabled = ok && d.Style == "RAW" && !d.IsOffline;
            BtnClean.IsEnabled = ok && d.Style != "RAW" && d.Segments.Any(s => !s.IsFree && !s.IsPendingNew)
                                 && !d.IsBoot && !d.IsSystem && !d.IsOffline && !d.IsReadOnly;
            BtnDetails.IsEnabled = d != null;
            bool emptyDisk = d != null && d.Segments.All(s => s.IsFree || s.Kind == SegmentKind.Reserved);
            BtnConvert.Content = d != null && d.Style == "MBR" ? "Convert to GPT" : "Convert to MBR";
            BtnConvert.IsEnabled = editable && (d.Style == "GPT" || d.Style == "MBR") && emptyDisk && !d.IsBoot && !d.IsSystem;
            BtnConvert.ToolTip = d != null && (d.Style == "GPT" || d.Style == "MBR") && !emptyDisk
                ? "Only empty disks can be converted. Delete or clean the partitions first."
                : "Switch an empty disk between GPT and MBR";
            BtnEject.IsEnabled = ok && d.IsRemovable && !d.HasPending;
            BtnEject.Visibility = d != null && d.IsRemovable ? Visibility.Visible : Visibility.Collapsed;
            BtnOnline.IsEnabled = ok && !d.IsBoot && !d.IsSystem && !d.HasPending;
            BtnOnline.Content = d != null && d.IsOffline ? "Bring online" : "Take offline";
        }

        void UpdatePendingPanel()
        {
            bool any = _ops.Count > 0;
            PendingEmpty.Visibility = any ? Visibility.Collapsed : Visibility.Visible;
            PendingTitle.Text = any ? $"Pending changes ({_ops.Count})" : "Pending changes";
            BtnApply.IsEnabled = any && !_busy && _maintenance == 0;
            BtnUndo.IsEnabled = any && !_busy;
            BtnDiscard.IsEnabled = any && !_busy;
        }

        /// <summary>Queues an operation after checking it fits the current preview.</summary>
        void Queue(PendingOp op, long? selectOffset = null)
        {
            var disk = _preview.First(d => d.Number == op.DiskNumber).Clone();
            try { op.Apply(disk); }
            catch (Exception ex)
            {
                Dialogs.Info(this, "Can't do that", ex.Message, danger: true);
                return;
            }
            _ops.Add(op);
            RebuildPreview(op.DiskNumber, selectOffset ?? op.Offset);
            SetStatus($"Queued: {op.Description}. Click Apply to make the change.");
        }

        IEnumerable<string> FreeLetters(char? include = null)
        {
            var realLetters = new HashSet<char>(_real.SelectMany(d => d.Segments).Where(s => s.Letter.HasValue).Select(s => s.Letter.Value));
            var used = new HashSet<char>();
            foreach (var drive in DriveInfo.GetDrives())
            {
                char c = char.ToUpperInvariant(drive.Name[0]);
                if (!realLetters.Contains(c)) used.Add(c);   // network drives, subst, card readers...
            }
            foreach (var s in _preview.SelectMany(d => d.Segments))
                if (s.Letter.HasValue) used.Add(s.Letter.Value);
            for (char c = 'C'; c <= 'Z'; c++)
                if (!used.Contains(c) || c == include) yield return c.ToString();
        }

        void Refresh_Click(object sender, RoutedEventArgs e) => _ = ReloadAsync("Reading disks...");

        void Open_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            if (p == null || !p.Letter.HasValue || p.IsPendingNew || !string.IsNullOrEmpty(p.PendingNote)) return;
            try { Process.Start("explorer.exe", p.Letter + ":\\"); } catch { }
        }

        void Letter_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            var letters = FreeLetters().ToList();
            if (letters.Count == 0) { Dialogs.Info(this, "Change letter", "There are no free drive letters."); return; }
            var r = Dialogs.Form(this, "Change drive letter", $"Partition: {p.DisplayName} ({p.SizeText}, disk {p.DiskNumber})", new[]
            {
                new Field { Name = "L", Label = "New letter", Kind = FieldKind.Combo, Items = letters },
            }, "Queue");
            if (r == null) return;
            Queue(new LetterOp(p.DiskNumber, p.Offset, Describe(p), ((string)r["L"])[0]));
        }

        void NoLetter_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            if (!Dialogs.Confirm(this, "Remove drive letter",
                $"Remove {p.LetterText} from {p.DisplayName}?\n\nPrograms that use this letter won't find the drive any more. No data is deleted.",
                "Queue")) return;
            Queue(new LetterOp(p.DiskNumber, p.Offset, Describe(p), null));
        }

        void Label_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            var r = Dialogs.Form(this, "Rename volume", $"Partition: {Describe(p)}", new[]
            {
                new Field { Name = "Label", Label = "Label", Default = p.Label, Hint = "NTFS allows up to 32 characters, FAT32 and exFAT 11." },
            }, "Queue");
            if (r == null) return;
            Queue(new LabelOp(p.DiskNumber, p.Offset, Describe(p), (string)r["Label"]));
        }

        void Format_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            string def = FileSystems.Contains(p.FileSystem) ? p.FileSystem : "NTFS";
            var r = Dialogs.Form(this, "Format", $"Formatting ERASES EVERYTHING on {Describe(p)}.", new[]
            {
                new Field { Name = "FS", Label = "File system", Kind = FieldKind.Combo, Items = FileSystems, Default = def,
                            Hint = "Windows can only format FAT32 up to 32 GB. ReFS may not be available on Windows Home." },
                new Field { Name = "Label", Label = "Label", Default = p.Label },
                new Field { Name = "Quick", Label = "Quick format", Kind = FieldKind.Check, Default = true },
            }, "Queue format", danger: true);
            if (r == null) return;
            Queue(new FormatOp(p.DiskNumber, p.Offset, Describe(p), (string)r["FS"], (string)r["Label"], (bool)r["Quick"]));
        }

        async void Resize_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            var disk = SelDisk;

            // Windows decides how far a partition can shrink (unmovable files); the preview decides how far it can grow.
            SetBusy(true, "Checking how far this partition can shrink...");
            long min;
            bool minIsEstimate = false;
            try
            {
                var real = await Task.Run(() => _svc.GetSupportedSize(p.DiskNumber, p.Offset));
                min = real.Min;
            }
            catch (Exception ex) when (!Elevation.IsAdmin)
            {
                // Without admin rights Windows may not report the minimum; estimate from used space.
                _ = ex;
                min = p.VolumeSize.HasValue && p.FreeBytes.HasValue ? p.VolumeSize.Value - p.FreeBytes.Value + 64 * Fmt.MB : 64 * Fmt.MB;
                minIsEstimate = true;
            }
            catch (Exception ex)
            {
                SetBusy(false, "");
                Dialogs.Info(this, "Shrink / Extend", "Windows can't resize this partition:\n\n" + ex.Message, danger: true);
                return;
            }
            SetBusy(false, "Ready");

            var next = disk.Segments.SkipWhile(s => !ReferenceEquals(s, p)).Skip(1).FirstOrDefault();
            long max = p.Size + (next != null && next.IsFree ? next.Size : 0);
            min = Math.Min(min, p.Size);
            if (IsRefs(p)) { min = p.Size; minIsEstimate = false; }   // ReFS can grow but not shrink

            string note = $"Partition: {Describe(p)}\n\nIt can be resized between {Fmt.Size(min)} and {Fmt.Size(max)}.";
            if (minIsEstimate)
                note += "\n\nThe smallest size is an estimate from the used space. Windows checks the exact limit when you apply.";
            if (IsRefs(p))
                note += "\n\nReFS volumes can only be extended, not shrunk.";
            if (max - p.Size < DiskInfo.MinGap)
            {
                if (IsRefs(p))
                {
                    Dialogs.Info(this, "Shrink / Extend", $"{Describe(p)} is ReFS, which can only be extended, and there's no unallocated space right after it.");
                    return;
                }
                note += "\n\nThere's no unallocated space right after it, so it can only shrink. (Deleting the next partition would free space.)";
            }

            long freeAfter = next != null && next.IsFree ? next.Size : 0;
            long minSize = min;
            Func<long, long> snap = v => Math.Abs(max - v) < DiskInfo.MinGap ? max : v / Fmt.MB * Fmt.MB;
            Func<long?, (string, bool)> live = v =>
            {
                if (v == null) return ("Enter a size, for example 250 GB.", false);
                long s = snap(v.Value);
                if (s < minSize) return ($"Too small. The minimum is {Fmt.Size(minSize)}.", false);
                if (s > max) return ($"Too large. The maximum is {Fmt.Size(max)}.", false);
                long delta = s - p.Size;
                if (Math.Abs(delta) < Fmt.MB) return ("Same as the current size.", true);
                string vol = p.FreeBytes.HasValue
                    ? $"\nFree space on the volume afterwards: about {Fmt.Size(Math.Max(0, p.FreeBytes.Value + delta))}."
                    : "";
                if (delta < 0)
                    return ($"Shrinks by {Fmt.Size(-delta)}, leaving {Fmt.Size(freeAfter - delta)} unallocated after it.{vol}", true);
                long left = freeAfter - delta;
                return ($"Extends by {Fmt.Size(delta)}, " +
                        (left < DiskInfo.MinGap ? "using all of the unallocated space after it." : $"leaving {Fmt.Size(left)} unallocated after it.") + vol, true);
            };

            var r = Dialogs.Form(this, "Shrink / Extend", note, new[]
            {
                new Field { Name = "Size", Label = "New size", Kind = FieldKind.Size, Default = Dialogs.GbText(p.Size),
                            Hint = $"Smallest: {Dialogs.GbText(min)} GB   Largest: {Dialogs.GbText(max)} GB", Live = live },
            }, "Queue");
            if (r == null) return;
            var size = r["Size"] as long?;
            if (size == null) { Dialogs.Info(this, "Shrink / Extend", "Enter a valid size."); return; }
            long newSize = size.Value;
            if (Math.Abs(max - newSize) < DiskInfo.MinGap) newSize = max;
            if (Math.Abs(p.Size - newSize) < Fmt.MB) return;
            newSize = newSize == max ? newSize : newSize / Fmt.MB * Fmt.MB;
            if (newSize < min || newSize > max)
            {
                Dialogs.Info(this, "Shrink / Extend", $"The size must be between {Fmt.Size(min)} and {Fmt.Size(max)}.");
                return;
            }
            Queue(new ResizeOp(p.DiskNumber, p.Offset, Describe(p), p.Size, newSize));
        }

        void New_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            var letters = new List<string> { NoLetter };
            letters.AddRange(FreeLetters());
            var fsList = FileSystems.Concat(new[] { NoFormat }).ToList();

            Func<long?, (string, bool)> live = v =>
            {
                if (v == null) return ("Enter a size, for example 250 GB.", false);
                long start = (p.Offset + Fmt.MB - 1) / Fmt.MB * Fmt.MB;
                long room = p.End - start;
                if (v.Value > room + DiskInfo.MinGap) return ($"Too large. The most you can use here is {Fmt.Size(room)}.", false);
                long length = (room - v.Value < DiskInfo.MinGap ? room : v.Value) / Fmt.MB * Fmt.MB;
                if (length < 8 * Fmt.MB) return ("Too small. The minimum is 8 MB.", false);
                long rest = p.End - start - length;
                return (rest < DiskInfo.MinGap
                    ? $"Uses all {Fmt.Size(length)} of the unallocated space."
                    : $"Creates a {Fmt.Size(length)} partition, leaving {Fmt.Size(rest)} unallocated.", true);
            };

            var r = Dialogs.Form(this, "New partition", $"Unallocated space: {p.SizeText} on disk {p.DiskNumber}.", new[]
            {
                new Field { Name = "Size", Label = "Size", Kind = FieldKind.Size, Default = Dialogs.GbText(p.Size), Hint = "Leave as is to use all of the space.", Live = live },
                new Field { Name = "Letter", Label = "Drive letter", Kind = FieldKind.Combo, Items = letters, Default = letters.Count > 1 ? letters[1] : NoLetter },
                new Field { Name = "FS", Label = "File system", Kind = FieldKind.Combo, Items = fsList, Default = "NTFS" },
                new Field { Name = "Label", Label = "Label", Default = "New Volume" },
            }, "Queue");
            if (r == null) return;
            var size = r["Size"] as long?;
            if (size == null) { Dialogs.Info(this, "New partition", "Enter a valid size."); return; }

            long offset = (p.Offset + Fmt.MB - 1) / Fmt.MB * Fmt.MB;       // align to 1 MB
            long avail = p.End - offset;
            if (size.Value > avail + DiskInfo.MinGap)
            {
                Dialogs.Info(this, "New partition", $"That's more than the {Fmt.Size(avail)} available here.");
                return;
            }
            long want = avail - size.Value < DiskInfo.MinGap ? avail : size.Value;
            long len = Math.Min(want, avail) / Fmt.MB * Fmt.MB;
            if (len < 8 * Fmt.MB) { Dialogs.Info(this, "New partition", "That size is too small."); return; }

            string letter = (string)r["Letter"];
            string fs = (string)r["FS"];
            Queue(new CreateOp(p.DiskNumber, offset, len,
                letter == NoLetter ? (char?)null : letter[0],
                fs == NoFormat ? null : fs,
                (string)r["Label"]));
        }

        void Delete_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;

            if (p.IsPendingNew)
            {
                // Not on disk yet: just drop the create and anything queued on it.
                var create = _ops.OfType<CreateOp>().LastOrDefault(o => o.DiskNumber == p.DiskNumber && o.Offset == p.Offset);
                if (create != null)
                {
                    int idx = _ops.IndexOf(create);
                    foreach (var op in _ops.Skip(idx).Where(o => o.DiskNumber == p.DiskNumber && o.Offset == p.Offset).ToList())
                        _ops.Remove(op);
                    RebuildPreview(p.DiskNumber, p.Offset);
                    SetStatus("Removed the queued new partition.");
                    return;
                }
            }

            string extra = "";
            if (p.Kind == SegmentKind.Recovery) extra = "\n\nThis is a recovery partition. Windows recovery tools that live on it will stop working.";
            else if (p.Kind == SegmentKind.Reserved) extra = "\n\nThis is a Microsoft Reserved partition. Windows normally expects one on GPT disks.";
            else if (p.Kind == SegmentKind.Foreign) extra = "\n\nWindows can't read this partition. It may belong to Linux or another operating system.";

            if (!Dialogs.Confirm(this, "Delete partition",
                    $"Delete {Describe(p)}?\n\nThis permanently erases ALL DATA on it once you apply the changes.{extra}",
                    "Yes", danger: true, cancelText: "No")) return;
            Queue(new DeleteOp(p.DiskNumber, p.Offset, Describe(p)));
        }

        void Clean_Click(object sender, RoutedEventArgs e)
        {
            var d = SelDisk;
            var named = d.Segments.Where(s => !s.IsFree).Select(s => "• " + Describe(s)).ToList();
            string list = named.Count == 0 ? "" : "\n\nThese partitions will be removed:\n" + string.Join("\n", named);
            const string Gpt = "Initialize as GPT, ready for new partitions";
            const string Mbr = "Initialize as MBR";
            const string Raw = "Leave it uninitialized";
            var r = Dialogs.Form(this, "Clean disk",
                $"This removes EVERY partition on disk {d.Number} ({d.Model}, {d.SizeText}) and all the data on them once you apply the changes.{list}",
                new[]
                {
                    new Field { Name = "After", Label = "Afterwards", Kind = FieldKind.Combo, Items = new[] { Gpt, Mbr, Raw }, Default = Gpt },
                }, "Queue clean", danger: true);
            if (r == null) return;
            string target = $"disk {d.Number} ({d.Model})";
            Queue(new CleanOp(d.Number, target));
            string after = (string)r["After"];
            if (after != Raw) Queue(new InitializeOp(d.Number, after == Mbr ? "MBR" : "GPT"));
        }

        void Convert_Click(object sender, RoutedEventArgs e)
        {
            var d = SelDisk;
            string to = d.Style == "MBR" ? "GPT" : "MBR";
            string why = to == "MBR"
                ? "MBR is only needed for very old PCs or devices that can't read GPT. It allows at most 4 primary partitions and 2 TB."
                : "GPT is the modern standard: no 2 TB limit and up to 128 partitions.";
            if (!Dialogs.Confirm(this, "Convert disk", $"Convert disk {d.Number} ({d.Model}) from {d.Style} to {to}?\n\n{why}", "Queue")) return;
            Queue(new ConvertOp(d.Number, $"disk {d.Number} ({d.Model})", to));
        }

        async void Eject_Click(object sender, RoutedEventArgs e)
        {
            var d = SelDisk;
            if (d == null) return;
            SetBusy(true, $"Ejecting disk {d.Number}...");
            string error = null;
            try { await Task.Run(() => _svc.Eject(d.Number)); }
            catch (Exception ex) { error = ex.Message; }
            SetBusy(false);
            if (error != null)
            {
                SetStatus("Eject failed.");
                Dialogs.Info(this, "Eject", error, danger: true);
                return;
            }
            await ReloadAsync("Refreshing...", $"{d.Model} was ejected. It's safe to unplug.");
        }

        void Check_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            RunMaintenance(new CheckOp(p.DiskNumber, p.Offset, Describe(p)), "Error scan", $"Scanning {p.DisplayName} for errors...");
        }

        void Optimize_Click(object sender, RoutedEventArgs e)
        {
            var p = SelSeg;
            RunMaintenance(new OptimizeOp(p.DiskNumber, p.Offset, Describe(p)), "Optimize",
                $"Optimizing {p.DisplayName}... On a hard disk this can take a long time; you can keep browsing meanwhile.");
        }

        /// <summary>Runs a scan or optimization in the background. Changes are blocked until it finishes.</summary>
        async void RunMaintenance(PendingOp op, string title, string status)
        {
            _maintenance++;
            SetBusy(false, status);
            RunResult res;
            try { res = await Elevation.RunAsync(new[] { op }, _svc, null); }
            finally { _maintenance--; }
            SetBusy(false);
            if (res.Cancelled) { SetStatus("Administrator permission was declined. Nothing was done."); return; }
            if (res.Error != null)
            {
                SetStatus($"{title} failed.");
                Dialogs.Info(this, title, res.Error, danger: true);
                return;
            }
            string msg = res.Messages.Count > 0 ? string.Join("\n\n", res.Messages) : $"{op.Description}: done.";
            SetStatus(msg.Replace("\n", " "));
            Dialogs.Info(this, title, msg);
            _autoRefresh.Stop();
            _autoRefresh.Start();   // pick up any health change quietly
        }

        void Update_Click(object sender, RoutedEventArgs e)
        {
            try { Process.Start(_update?.Url ?? UpdateChecker.ReleasesUrl); } catch { }
        }

        void Details_Click(object sender, RoutedEventArgs e)
        {
            var d = SelDisk;
            if (d == null) return;
            Dialogs.DiskDetails(this, _svc, d.Number, $"Disk {d.Number}  -  {d.Model}");
        }

        void Init_Click(object sender, RoutedEventArgs e)
        {
            var d = SelDisk;
            var r = Dialogs.Form(this, "Initialize disk", $"Disk {d.Number}: {d.Model} ({d.SizeText}) is not initialized.", new[]
            {
                new Field { Name = "Style", Label = "Partition style", Kind = FieldKind.Combo, Items = new[] { "GPT", "MBR" },
                            Hint = "GPT is right for almost every modern PC. MBR only for very old systems or disks under 2 TB that must boot in legacy BIOS mode." },
            }, "Queue");
            if (r == null) return;
            Queue(new InitializeOp(d.Number, (string)r["Style"]));
        }

        async void Online_Click(object sender, RoutedEventArgs e)
        {
            var d = SelDisk;
            bool goOnline = d.IsOffline;
            if (!goOnline && !Dialogs.Confirm(this, "Take disk offline",
                    $"Take disk {d.Number} ({d.Model}) offline now?\n\nIts drives disappear until you bring it back online. No data is deleted. This happens immediately - it isn't queued.",
                    "Take offline")) return;

            SetBusy(true, goOnline ? "Bringing disk online..." : "Taking disk offline...");
            var result = await Elevation.RunAsync(new PendingOp[] { new OnlineOp(d.Number, goOnline) }, _svc, null);
            if (result.Cancelled)
            {
                SetBusy(false, "Administrator permission was declined. Nothing was changed.");
                return;
            }
            if (result.Error != null)
            {
                SetBusy(false, "");
                Dialogs.Info(this, "Error", result.Error, danger: true);
            }
            if (result.Error == null && goOnline)
            {
                SetStatus("Disk is online. Waiting for Windows to mount its volumes...");
                await Task.Delay(2500);
            }
            string done = result.Error != null ? null : goOnline ? $"Disk {d.Number} is online." : $"Disk {d.Number} is offline.";
            await ReloadAsync("Refreshing...", done);
        }

        static bool IsNtfs(Segment p) => string.Equals(p.FileSystem, "NTFS", StringComparison.OrdinalIgnoreCase);
        static bool IsRefs(Segment p) => string.Equals(p.FileSystem, "ReFS", StringComparison.OrdinalIgnoreCase);
        static bool CanResize(Segment p) => IsNtfs(p) || IsRefs(p);

        static string Describe(Segment p)
        {
            string name = string.Join(" ", new[] { p.LetterText, p.Label }.Where(s => !string.IsNullOrEmpty(s)));
            if (string.IsNullOrEmpty(name)) name = p.TypeName;
            return $"{name} ({p.SizeText}, disk {p.DiskNumber})";
        }

        // ------------------------------------------------------------------ queue

        void Undo_Click(object sender, RoutedEventArgs e)
        {
            if (_ops.Count == 0) return;
            var op = _ops[_ops.Count - 1];
            _ops.RemoveAt(_ops.Count - 1);
            RebuildPreview(op.DiskNumber);
            SetStatus("Undone: " + op.Description);
        }

        void Discard_Click(object sender, RoutedEventArgs e)
        {
            if (_ops.Count == 0) return;
            if (!Dialogs.Confirm(this, "Discard changes", $"Discard all {_ops.Count} pending changes?", "Discard")) return;
            _ops.Clear();
            RebuildPreview();
            SetStatus("All pending changes discarded.");
        }

        async void Apply_Click(object sender, RoutedEventArgs e)
        {
            if (_ops.Count == 0 || _busy) return;
            var ops = _ops.ToList();
            bool destructive = ops.Any(o => o.Destructive);
            string list = string.Join("\n", ops.Select((o, i) => $"{i + 1}. {o.Description}"));
            string text = $"These changes will be made now, in this order:\n\n{list}";
            if (destructive) text += "\n\nSome of them permanently erase data. Make sure you have backups.";
            if (!Dialogs.Confirm(this, "Apply changes", text, $"Apply {ops.Count} change{(ops.Count == 1 ? "" : "s")}", destructive)) return;

            SetBusy(true, Elevation.IsAdmin ? "Applying changes..." : "Waiting for administrator permission...");
            var sw = Stopwatch.StartNew();
            var result = await Elevation.RunAsync(ops, _svc, step => Dispatcher.BeginInvoke(new Action(() =>
            {
                int i = Math.Min(Math.Max(step, 0), ops.Count - 1);
                SetStatus($"Applying {i + 1} of {ops.Count}: {ops[i].Description}");
            })));
            if (result.Cancelled)
            {
                SetBusy(false, "Administrator permission was declined. Nothing was changed - your changes are still queued.");
                return;
            }
            int done = result.Done;
            string error = result.Error;
            _ops.Clear();
            SetBusy(false);

            if (error != null)
            {
                await ReloadAsync("Refreshing...", $"{done} of {ops.Count} changes applied - one failed.");
                string failed = done < ops.Count ? ops[done].Description : "(unknown)";
                string msg = $"{done} of {ops.Count} changes were applied.\n\nThis one failed:\n{failed}\n\n{error}";
                if (done < ops.Count && ops[done] is CreateOp)
                    msg += "\n\nThe partition itself may have been created. Check the list after the refresh - you can format it, give it a letter or delete it from there.";
                if (done + 1 < ops.Count) msg += "\n\nThe changes after it were not applied and have been removed from the queue.";
                Dialogs.Info(this, "Apply changes", msg, danger: true);
            }
            else
            {
                double secs = sw.Elapsed.TotalSeconds;
                await ReloadAsync("Refreshing...", $"All {ops.Count} change{(ops.Count == 1 ? "" : "s")} applied in {secs:0.0} s.");
            }
        }

        protected override void OnClosing(CancelEventArgs e)
        {
            if (_busy && _ops.Count > 0)
            {
                Dialogs.Info(this, "Please wait", "Changes are being applied. Close the app when they're done.");
                e.Cancel = true;
                return;
            }
            if (_ops.Count > 0 && !Dialogs.Confirm(this, "Discard changes?",
                    $"You have {_ops.Count} pending change{(_ops.Count == 1 ? "" : "s")} that haven't been applied. Close anyway?", "Close and discard"))
            {
                e.Cancel = true;
                return;
            }
            base.OnClosing(e);
        }
    }
}
