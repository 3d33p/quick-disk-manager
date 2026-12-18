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
