using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Security.Principal;
using System.Text;
using System.Threading.Tasks;
using QuickDiskManager.Storage;

namespace QuickDiskManager.UI
{
    public sealed class RunResult
    {
        public int Done;
        public string Error;
        /// <summary>The administrator prompt was declined; nothing ran.</summary>
        public bool Cancelled;
    }

    /// <summary>
    /// The app runs as the normal user, so global hotkeys of other apps (Print Screen tools, Discord...)
    /// keep working while it has focus. Disk changes need administrator rights, so they're handed to
    /// a second, elevated copy of the exe ("--apply job result"), which exits as soon as it's done.
    /// </summary>
    public static class Elevation
    {
        public static bool IsAdmin
        {
            get
            {
                using (var id = WindowsIdentity.GetCurrent())
                    return new WindowsPrincipal(id).IsInRole(WindowsBuiltInRole.Administrator);
            }
        }

        static string ExePath => Process.GetCurrentProcess().MainModule.FileName;

        /// <summary>Runs operations in order, stopping at the first failure. onStep gets the index about to run.</summary>
        public static RunResult Execute(IList<PendingOp> ops, StorageService svc, Action<int> onStep)
        {
            var r = new RunResult();
            var ctx = new ExecContext();
            foreach (var op in ops)
            {
                onStep?.Invoke(r.Done);
                try { op.Execute(svc, ctx); }
                catch (Exception ex) { r.Error = ex.Message; break; }
                r.Done++;
            }
            return r;
        }

        public static Task<RunResult> RunAsync(IList<PendingOp> ops, StorageService svc, Action<int> onStep) =>
            Task.Run(() => IsAdmin ? Execute(ops, svc, onStep) : RunElevated(ops, onStep));

        static RunResult RunElevated(IList<PendingOp> ops, Action<int> onStep)
        {
            string dir = Path.Combine(Path.GetTempPath(), "QuickDiskManager");
            Directory.CreateDirectory(dir);
            string id = Guid.NewGuid().ToString("N");
            string job = Path.Combine(dir, id + ".job");
            string result = Path.Combine(dir, id + ".result");
            File.WriteAllLines(job, ops.Select(o => o.Encode()), new UTF8Encoding(false));
            try
            {
                var psi = new ProcessStartInfo(ExePath, $"--apply \"{job}\" \"{result}\"")
                {
                    UseShellExecute = true,
                    Verb = "runas",
                    WindowStyle = ProcessWindowStyle.Hidden,
                };
                Process proc;
                try { proc = Process.Start(psi); }
                catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) // user said No to UAC
                {
                    return new RunResult { Cancelled = true };
                }
                if (proc == null) return new RunResult { Error = "Couldn't start the administrator helper." };

                using (proc)
                {
                    int last = -1;
                    while (!proc.WaitForExit(250))
                    {
                        int step = ReadStep(result);
                        if (step != last) { last = step; onStep?.Invoke(step); }
                    }
                }
                return ReadResult(result);
            }
            finally
            {
                TryDelete(job);
                TryDelete(result);
            }
        }

        static string[] ReadLines(string path)
        {
            try
            {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
                using (var sr = new StreamReader(fs, Encoding.UTF8))
                {
                    return sr.ReadToEnd().Split(new[] { '\n' }, StringSplitOptions.RemoveEmptyEntries)
                             .Select(l => l.Trim()).Where(l => l.Length > 0).ToArray();
                }
            }
            catch { return new string[0]; }
        }

        static int ReadStep(string path)
        {
            var line = ReadLines(path).LastOrDefault(l => l.StartsWith("STEP "));
            return line != null && int.TryParse(line.Substring(5), out int n) ? n : 0;
        }

        static RunResult ReadResult(string path)
        {
            var lines = ReadLines(path);
            var r = new RunResult();
            var fail = lines.LastOrDefault(l => l.StartsWith("FAIL "));
            var done = lines.LastOrDefault(l => l.StartsWith("DONE "));
            if (fail != null)
            {
                var parts = fail.Split(' ');
                int.TryParse(parts[1], out r.Done);
                try { r.Error = OpCodec.Dec(parts.Length > 2 ? parts[2] : ""); } catch { r.Error = "Unknown error."; }
                if (string.IsNullOrEmpty(r.Error)) r.Error = "Unknown error.";
            }
            else if (done != null)
            {
                int.TryParse(done.Substring(5), out r.Done);
            }
            else
            {
                r.Done = ReadStep(path);
                r.Error = "The administrator helper stopped without reporting a result.";
            }
            return r;
        }

        static void TryDelete(string path)
        {
            try { if (File.Exists(path)) File.Delete(path); } catch { }
        }

        /// <summary>Entry point of the elevated copy. Returns the process exit code.</summary>
        public static int RunHelper(string job, string result)
        {
            using (var w = new StreamWriter(new FileStream(result, FileMode.Create, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete),
                                            new UTF8Encoding(false)) { AutoFlush = true })
            {
                List<PendingOp> ops;
                try
                {
                    ops = File.ReadAllLines(job, Encoding.UTF8).Where(l => l.Trim().Length > 0).Select(PendingOp.Decode).ToList();
                }
                catch (Exception ex)
                {
                    w.WriteLine("FAIL 0 " + OpCodec.Enc("Couldn't read the list of changes: " + ex.Message));
                    return 2;
                }
                var r = Execute(ops, new StorageService(), n => w.WriteLine("STEP " + n));
                w.WriteLine(r.Error == null ? "DONE " + r.Done : $"FAIL {r.Done} {OpCodec.Enc(r.Error)}");
                return r.Error == null ? 0 : 1;
            }
        }

        /// <summary>Starts an elevated copy of the app. Returns false if the prompt was declined.</summary>
        public static bool RestartAsAdmin()
        {
            try
            {
                Process.Start(new ProcessStartInfo(ExePath) { UseShellExecute = true, Verb = "runas" });
                return true;
            }
            catch (Win32Exception) { return false; }
        }
    }
}
