using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Controls;
using QuickDiskManager.Storage;

namespace QuickDiskManager.UI
{
    public enum FieldKind { Text, Combo, Check, Size }

    public sealed class Field
    {
        public string Name;
        public string Label;
        public FieldKind Kind = FieldKind.Text;
        public IList<string> Items;
        public object Default;
        public string Hint;
        /// <summary>Size fields only: called as the value changes; returns a live explanation and whether the value is valid.</summary>
        public Func<long?, (string Text, bool Ok)> Live;
    }

    /// <summary>Small themed dialogs built in code, so they follow light/dark mode.</summary>
    public static class Dialogs
    {
        static Window NewWindow(Window owner, string title)
        {
            var w = new Window
            {
                Title = title,
                SizeToContent = SizeToContent.WidthAndHeight,
                ResizeMode = ResizeMode.NoResize,
                ShowInTaskbar = false,
                FontFamily = new System.Windows.Media.FontFamily("Segoe UI"),
                FontSize = 13,
            };
            if (owner != null && owner.IsLoaded) { w.Owner = owner; w.WindowStartupLocation = WindowStartupLocation.CenterOwner; }
            else w.WindowStartupLocation = WindowStartupLocation.CenterScreen;
            w.SetResourceReference(Control.BackgroundProperty, "WindowBg");
            w.SetResourceReference(Control.ForegroundProperty, "Text");
            ThemeManager.Attach(w);
            return w;
        }

        static TextBlock Text(string text, double maxWidth = 440)
        {
            return new TextBlock { Text = text, TextWrapping = TextWrapping.Wrap, MaxWidth = maxWidth };
        }

        /// <summary>Shows a form. Returns the values by field name, or null if cancelled.</summary>
        public static Dictionary<string, object> Form(Window owner, string title, string note, IEnumerable<Field> fields,
                                                      string okText = "OK", bool danger = false, string cancelText = "Cancel")
        {
            var w = NewWindow(owner, title);
            var panel = new StackPanel { Margin = new Thickness(22), MinWidth = 380 };

            if (!string.IsNullOrEmpty(note))
            {
                var t = Text(note);
                t.Margin = new Thickness(0, 0, 0, 16);
                if (danger) { t.SetResourceReference(TextBlock.ForegroundProperty, "Danger"); t.FontWeight = FontWeights.SemiBold; }
                panel.Children.Add(t);
            }

            var getters = new Dictionary<string, Func<object>>();
            UIElement firstInput = null;
            foreach (var f in fields ?? Enumerable.Empty<Field>())
            {
                if (f.Kind != FieldKind.Check)
                {
                    var l = new TextBlock { Text = f.Label, Margin = new Thickness(0, 0, 0, 5) };
                    l.SetResourceReference(TextBlock.ForegroundProperty, "SubText");
                    panel.Children.Add(l);
                }

                FrameworkElement ctrl;
                TextBlock liveBlock = null;
                switch (f.Kind)
                {
                    case FieldKind.Combo:
                    {
                        var c = new ComboBox();
                        foreach (var item in f.Items) c.Items.Add(item);
                        c.SelectedItem = f.Default as string ?? f.Items.FirstOrDefault();
                        getters[f.Name] = () => c.SelectedItem as string;
                        ctrl = c;
                        break;
                    }
                    case FieldKind.Check:
                    {
                        var c = new CheckBox { Content = f.Label, IsChecked = f.Default is bool b && b };
                        getters[f.Name] = () => c.IsChecked == true;
                        ctrl = c;
                        break;
                    }
                    case FieldKind.Size:
                    {
                        var dock = new DockPanel();
                        var unit = new ComboBox { Width = 76, Margin = new Thickness(8, 0, 0, 0) };
                        foreach (var u in new[] { "MB", "GB", "TB" }) unit.Items.Add(u);
                        unit.SelectedItem = "GB";
                        DockPanel.SetDock(unit, Dock.Right);
                        dock.Children.Add(unit);
                        var box = new TextBox { Text = Convert.ToString(f.Default, CultureInfo.CurrentCulture) };
                        dock.Children.Add(box);
                        getters[f.Name] = () => ParseSize(box.Text, unit.SelectedItem as string);
                        ctrl = dock;
                        firstInput = firstInput ?? box;
                        if (f.Live != null)
                        {
                            var live = new TextBlock { TextWrapping = TextWrapping.Wrap, MaxWidth = 440, Margin = new Thickness(0, 0, 0, 14), FontWeight = FontWeights.SemiBold };
                            var calc = f.Live;
                            Action refresh = () =>
                            {
                                var res = calc(ParseSize(box.Text, unit.SelectedItem as string));
                                live.Text = res.Text;
                                live.SetResourceReference(TextBlock.ForegroundProperty, res.Ok ? "Text" : "Danger");
                            };
                            box.TextChanged += (s, e) => refresh();
                            unit.SelectionChanged += (s, e) => refresh();
                            refresh();
                            liveBlock = live;
                        }
                        break;
                    }
                    default:
                    {
                        var box = new TextBox { Text = f.Default as string ?? "" };
                        getters[f.Name] = () => box.Text.Trim();
                        ctrl = box;
                        firstInput = firstInput ?? box;
                        break;
                    }
                }
                ctrl.Margin = new Thickness(0, 0, 0, string.IsNullOrEmpty(f.Hint) ? 14 : 4);
                panel.Children.Add(ctrl);
                if (!string.IsNullOrEmpty(f.Hint))
                {
                    var h = new TextBlock { Text = f.Hint, FontSize = 11.5, Margin = new Thickness(0, 0, 0, 14), TextWrapping = TextWrapping.Wrap, MaxWidth = 440 };
                    h.SetResourceReference(TextBlock.ForegroundProperty, "SubText");
                    panel.Children.Add(h);
                }
                if (liveBlock != null)
                {
                    if (string.IsNullOrEmpty(f.Hint)) ctrl.Margin = new Thickness(0, 0, 0, 6);
                    else ((FrameworkElement)panel.Children[panel.Children.Count - 1]).Margin = new Thickness(0, 0, 0, 6);
                    panel.Children.Add(liveBlock);
                }
            }

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 8, 0, 0) };
            var ok = new Button { Content = okText, IsDefault = true, MinWidth = 96, Margin = new Thickness(0, 0, 8, 0) };
            ok.SetResourceReference(FrameworkElement.StyleProperty, danger ? "DangerButton" : "AccentButton");
            ok.Click += (s, e) => w.DialogResult = true;
            buttons.Children.Add(ok);
            if (cancelText != null)
            {
                var cancel = new Button { Content = cancelText, IsCancel = true, MinWidth = 96, Margin = new Thickness(0) };
                buttons.Children.Add(cancel);
            }
            panel.Children.Add(buttons);

            w.Content = panel;
            if (firstInput != null) w.Loaded += (s, e) => firstInput.Focus();
            if (w.ShowDialog() != true) return null;
            return getters.ToDictionary(kv => kv.Key, kv => kv.Value());
        }

        public static bool Confirm(Window owner, string title, string text, string okText = "OK", bool danger = false, string cancelText = "Cancel")
            => Form(owner, title, text, null, okText, danger, cancelText) != null;

        public static void Info(Window owner, string title, string text, bool danger = false)
            => Form(owner, title, text, null, "OK", danger, cancelText: null);

        // ------------------------------------------------------------------ disk details & health

        static TextBlock SectionHeader(string text)
        {
            var t = new TextBlock { Text = text, FontSize = 15, FontWeight = FontWeights.SemiBold, Margin = new Thickness(0, 4, 0, 8) };
            return t;
        }

        static Grid RowsGrid(IEnumerable<KeyValuePair<string, string>> rows)
        {
            var g = new Grid { Margin = new Thickness(0, 0, 0, 16) };
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(160) });
            g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            int i = 0;
            foreach (var kv in rows)
            {
                g.RowDefinitions.Add(new RowDefinition { Height = GridLength.Auto });
                var k = new TextBlock { Text = kv.Key, Margin = new Thickness(0, 3, 12, 3) };
                k.SetResourceReference(TextBlock.ForegroundProperty, "SubText");
                var v = new TextBox
                {
                    Text = kv.Value, IsReadOnly = true, BorderThickness = new Thickness(0), Background = System.Windows.Media.Brushes.Transparent,
                    Padding = new Thickness(0), Margin = new Thickness(0, 3, 0, 3), TextWrapping = TextWrapping.Wrap,
                };
                v.SetResourceReference(Control.ForegroundProperty, "Text");
                v.Template = PlainTextBoxTemplate;
                Grid.SetRow(k, i); Grid.SetRow(v, i); Grid.SetColumn(v, 1);
                g.Children.Add(k); g.Children.Add(v);
                i++;
            }
            return g;
        }

        // A read-only, selectable text box without the input-field look.
        static readonly ControlTemplate PlainTextBoxTemplate = BuildPlainTemplate();
        static ControlTemplate BuildPlainTemplate()
        {
            var t = new ControlTemplate(typeof(TextBox));
            var host = new FrameworkElementFactory(typeof(ScrollViewer)) { Name = "PART_ContentHost" };
            t.VisualTree = host;
            return t;
        }

        static string ToText(string title, List<KeyValuePair<string, string>> a, string bTitle, List<KeyValuePair<string, string>> b)
        {
            var sb = new System.Text.StringBuilder();
            sb.AppendLine(title).AppendLine();
            foreach (var kv in a) sb.AppendLine($"{kv.Key}: {kv.Value}");
            if (b != null && b.Count > 0)
            {
                sb.AppendLine().AppendLine(bTitle);
                foreach (var kv in b) sb.AppendLine($"{kv.Key}: {kv.Value}");
            }
            return sb.ToString();
        }

        /// <summary>Shows identity and health details for a disk. Health counters load in the background.</summary>
        public static void DiskDetails(Window owner, StorageService svc, int disk, string title)
        {
            var w = NewWindow(owner, title);
            w.SizeToContent = SizeToContent.Height;
            w.Width = 560;
            w.MaxHeight = 820;

            var root = new DockPanel { Margin = new Thickness(22) };
            var body = new StackPanel();
            var scroll = new ScrollViewer { Content = body, VerticalScrollBarVisibility = ScrollBarVisibility.Auto };

            List<KeyValuePair<string, string>> info;
            try { info = svc.GetDiskDetails(disk); }
            catch (Exception ex) { info = new List<KeyValuePair<string, string>> { new KeyValuePair<string, string>("Error", ex.Message) }; }
            List<KeyValuePair<string, string>> health = null;

            body.Children.Add(SectionHeader("Disk"));
            body.Children.Add(RowsGrid(info));
            body.Children.Add(SectionHeader("Health"));
            var healthHost = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
            body.Children.Add(healthHost);

            var buttons = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right, Margin = new Thickness(0, 14, 0, 0) };
            var copy = new Button { Content = "Copy", MinWidth = 96, Margin = new Thickness(0, 0, 8, 0) };
            copy.Click += (s, e) =>
            {
                try { Clipboard.SetText(ToText(title, info, "Health", health)); copy.Content = "Copied"; } catch { }
            };
            var close = new Button { Content = "Close", MinWidth = 96, IsCancel = true, IsDefault = true, Margin = new Thickness(0) };
            close.SetResourceReference(FrameworkElement.StyleProperty, "AccentButton");
            close.Click += (s, e) => w.Close();
            buttons.Children.Add(copy);
            buttons.Children.Add(close);
            DockPanel.SetDock(buttons, Dock.Bottom);
            root.Children.Add(buttons);
            root.Children.Add(scroll);
            w.Content = root;

            Action<string, bool> message = (text, error) =>
            {
                healthHost.Children.Clear();
                var t = Text(text, 500);
                t.Margin = new Thickness(0, 0, 0, 8);
                t.SetResourceReference(TextBlock.ForegroundProperty, error ? "Danger" : "SubText");
                healthHost.Children.Add(t);
            };

            Func<bool, System.Threading.Tasks.Task> load = null;
            load = async allowElevation =>
            {
                message(allowElevation ? "Waiting for administrator permission..." : "Reading health counters...", false);
                var res = await Elevation.ReadHealthAsync(svc, disk, allowElevation);
                if (res.Rows != null)
                {
                    health = res.Rows;
                    healthHost.Children.Clear();
                    healthHost.Children.Add(RowsGrid(res.Rows));
                    var note = Text("Reported by the drive itself. Not every drive reports every value.", 500);
                    note.FontSize = 11.5;
                    note.SetResourceReference(TextBlock.ForegroundProperty, "SubText");
                    healthHost.Children.Add(note);
                }
                else if (res.NeedsAdmin)
                {
                    message(res.Error, false);
                    var b = new Button { Content = "Show health (asks for administrator rights)", HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0) };
                    b.Click += async (s, e) => await load(true);
                    healthHost.Children.Add(b);
                }
                else if (res.Cancelled)
                {
                    message("Administrator permission was declined, so health counters can't be shown.", false);
                }
                else
                {
                    message(res.Error, true);
                }
            };
            w.Loaded += async (s, e) => await load(false);
            w.ShowDialog();
        }

        /// <summary>Parses "500", "1.5" etc. in the given unit. Returns null if invalid.</summary>
        public static long? ParseSize(string text, string unit)
        {
            if (!double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.CurrentCulture, out double v) &&
                !double.TryParse((text ?? "").Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out v)) return null;
            if (v <= 0 || double.IsNaN(v) || double.IsInfinity(v)) return null;
            double mult = unit == "MB" ? Fmt.MB : unit == "TB" ? Fmt.TB : Fmt.GB;
            return (long)(v * mult);
        }

        /// <summary>Formats a byte count as a GB number for a text box.</summary>
        public static string GbText(long bytes) => (Math.Floor(bytes / (double)Fmt.MB) / 1024.0).ToString("0.##", CultureInfo.CurrentCulture);
    }
}
