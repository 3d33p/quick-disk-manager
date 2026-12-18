using System;
using System.IO;
using System.Net;
using System.Reflection;
using System.Text.RegularExpressions;
using System.Threading.Tasks;

namespace QuickDiskManager.UI
{
    public sealed class UpdateInfo
    {
        public Version Version;
        public string Tag;
        public string Url;
    }

    /// <summary>Asks GitHub for the latest release once at startup. Fails silently when offline.</summary>
    public static class UpdateChecker
    {
        public const string Repo = "3d33p/quick-disk-manager";
        public static string ReleasesUrl => $"https://github.com/{Repo}/releases/latest";

        public static Version CurrentVersion
        {
            get
            {
                var v = Assembly.GetExecutingAssembly().GetName().Version;
                return new Version(v.Major, v.Minor, Math.Max(0, v.Build));
            }
        }

        /// <summary>Returns the latest release if it is newer than this build, otherwise null.</summary>
        public static async Task<UpdateInfo> CheckAsync()
        {
            try
            {
                ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
                var req = (HttpWebRequest)WebRequest.Create($"https://api.github.com/repos/{Repo}/releases/latest");
                req.UserAgent = "QuickDiskManager/" + CurrentVersion;
                req.Accept = "application/vnd.github+json";
                req.Timeout = 8000;
                string json;
                using (var resp = await req.GetResponseAsync().ConfigureAwait(false))
                using (var reader = new StreamReader(resp.GetResponseStream()))
                    json = await reader.ReadToEndAsync().ConfigureAwait(false);

                string tag = Regex.Match(json, "\"tag_name\"\\s*:\\s*\"([^\"]+)\"").Groups[1].Value;
                var m = Regex.Match(tag, @"(\d+)\.(\d+)(?:\.(\d+))?");
                if (!m.Success) return null;
                var latest = new Version(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value),
                                         m.Groups[3].Success ? int.Parse(m.Groups[3].Value) : 0);
                if (latest <= CurrentVersion) return null;

                // The release's own page is the first html_url in the response (the author's comes later).
                string url = Regex.Match(json, "\"html_url\"\\s*:\\s*\"(https://github\\.com/[^\"]+/releases/[^\"]+)\"").Groups[1].Value;
                return new UpdateInfo { Version = latest, Tag = tag, Url = url.Length > 0 ? url : ReleasesUrl };
            }
            catch
            {
                return null;   // offline, rate-limited, blocked... not worth bothering the user about
            }
        }
    }
}
