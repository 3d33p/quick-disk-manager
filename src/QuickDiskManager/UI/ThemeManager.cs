using System;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Interop;
using Microsoft.Win32;

namespace QuickDiskManager.UI
{
    /// <summary>Follows the Windows "app mode" (light/dark) setting, live.</summary>
    public static class ThemeManager
    {
        public static bool IsDark { get; private set; }
        public static event Action Changed;

        public static void Init(Application app)
        {
            Apply(app, ReadSystemIsDark());
            SystemEvents.UserPreferenceChanged += (s, e) =>
            {
                if (e.Category != UserPreferenceCategory.General && e.Category != UserPreferenceCategory.VisualStyle) return;
                app.Dispatcher.BeginInvoke(new Action(() =>
                {
                    bool dark = ReadSystemIsDark();
                    if (dark != IsDark) Apply(app, dark);
                }));
            };
        }

        static bool ReadSystemIsDark()
        {
            try
            {
                using (var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
                {
                    return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
                }
            }
            catch { return false; }
        }

        static void Apply(Application app, bool dark)
        {
            IsDark = dark;
            var dict = new ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/QuickDiskManager;component/Themes/{(dark ? "Dark" : "Light")}.xaml")
            };
            app.Resources.MergedDictionaries[0] = dict;
            foreach (Window w in app.Windows) ApplyTitleBar(w);
            Changed?.Invoke();
        }

        [DllImport("dwmapi.dll")]
        static extern int DwmSetWindowAttribute(IntPtr hwnd, int attribute, ref int value, int size);

        /// <summary>Makes the native title bar match the theme (Windows 10 2004+ / Windows 11).</summary>
        public static void ApplyTitleBar(Window w)
        {
            var hwnd = new WindowInteropHelper(w).Handle;
            if (hwnd == IntPtr.Zero) return;
            int on = IsDark ? 1 : 0;
            try
            {
                if (DwmSetWindowAttribute(hwnd, 20, ref on, sizeof(int)) != 0)
                    DwmSetWindowAttribute(hwnd, 19, ref on, sizeof(int));
            }
            catch { /* older Windows: keep the default title bar */ }
        }

        /// <summary>Hooks a window so its title bar follows the theme.</summary>
        public static void Attach(Window w)
        {
            w.SourceInitialized += (s, e) => ApplyTitleBar(w);
        }
    }
}
