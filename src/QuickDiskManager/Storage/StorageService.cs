using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;

namespace QuickDiskManager.Storage
{
    public sealed class StorageException : Exception
    {
        public StorageException(string message) : base(message) { }
    }

    /// <summary>
    /// Talks to the Windows Storage Management API (root\Microsoft\Windows\Storage) - the same
    /// backend the PowerShell Get-Disk / Get-Partition / Format-Volume cmdlets use.
    /// All methods are blocking; call them from a background thread.
    /// </summary>
    public sealed class StorageService
    {
        const string StorageNs = @"\\.\root\Microsoft\Windows\Storage";
        const string CimV2Ns = @"\\.\root\cimv2";

        // GPT partition type GUIDs
        const string GptEfi = "c12a7328-f81f-11d2-ba4b-00a0c93ec93b";
        const string GptMsr = "e3c9e316-0b5c-4db8-817d-f92df00215ae";
        const string GptBasic = "ebd0a0a2-b9e5-4433-87c0-68b6b72699c7";
        const string GptRecovery = "de94bba4-06d1-4d40-a16a-bfd50179d6ac";
        const string GptLdmMeta = "5808c8aa-7e8f-42e0-85d2-e1e90434cfb3";
        const string GptLdmData = "af9b60a0-1431-4f62-bc68-3311714a69ad";
        const string GptLinuxFs = "0fc63daf-8483-4772-8e79-3d69d8477de4";
        const string GptLinuxSwap = "0657fd6d-a4ab-43c4-84e5-0933c84b4f4f";
        const string GptLinuxLvm = "e6d6d379-f507-44c2-a23c-238f2a3df928";
        const string GptLinuxHome = "933ac7e1-2eb4-4f13-b844-0e14e2aef915";
        const string GptBiosBoot = "21686148-6449-6e6f-744e-656564454649";
        const string GptStorageSpaces = "e75caf8f-f680-4cee-afa3-b001e56efc2d";

        static ManagementScope Connect(string ns)
        {
            var scope = new ManagementScope(ns);
            scope.Connect();
            return scope;
        }

        static List<ManagementObject> Query(ManagementScope scope, string wql)
        {
            using (var searcher = new ManagementObjectSearcher(scope, new ObjectQuery(wql)))
            {
                return searcher.Get().Cast<ManagementObject>().ToList();
            }
        }

        static long L(object v) => v == null ? 0 : Convert.ToInt64(v);
        static int I(object v) => v == null ? 0 : Convert.ToInt32(v);
        static bool B(object v) => v != null && Convert.ToBoolean(v);
        static string S(object v) => v as string ?? "";

        static char? Letter(object v)
        {
            if (v == null) return null;
            char c;
            if (v is char ch) c = ch;
            else
            {
                try { c = Convert.ToChar(v); } catch { return null; }
            }
            return char.IsLetter(c) ? char.ToUpperInvariant(c) : (char?)null;
        }

        static string HealthText(object v)
        {
            if (v == null) return "";
            switch (I(v))
            {
                case 0: return "Healthy";
                case 1: return "Warning";
                case 2: return "Unhealthy";
                default: return "Unknown";
            }
        }

        static string BusText(int bus)
        {
            switch (bus)
            {
                case 1: return "SCSI";
                case 2: return "ATAPI";
                case 3: return "ATA";
                case 4: return "1394";
                case 6: return "Fibre";
                case 7: return "USB";
                case 8: return "RAID";
                case 9: return "iSCSI";
                case 10: return "SAS";
                case 11: return "SATA";
                case 12: return "SD";
                case 13: return "MMC";
                case 15: return "VHD";
                case 16: return "Spaces";
                case 17: return "NVMe";
                default: return "Other";
            }
        }

        static string NormGuid(string g) => (g ?? "").Trim('{', '}', ' ').ToLowerInvariant();

        // ------------------------------------------------------------------ reading

        public List<DiskInfo> ReadAll()
        {
            var scope = Connect(StorageNs);

            var volumes = new Dictionary<string, ManagementObject>(StringComparer.OrdinalIgnoreCase);
            foreach (var v in Query(scope, "SELECT * FROM MSFT_Volume"))
            {
                var path = S(v["Path"]);
                if (path.Length > 0) volumes[path] = v;
            }

            var partsByDisk = Query(scope, "SELECT * FROM MSFT_Partition")
                .GroupBy(p => I(p["DiskNumber"]))
                .ToDictionary(g => g.Key, g => g.OrderBy(p => L(p["Offset"])).ToList());

            var disks = new List<DiskInfo>();
            foreach (var d in Query(scope, "SELECT * FROM MSFT_Disk"))
            {
                int number = I(d["Number"]);
                int style = I(d["PartitionStyle"]);
                var disk = new DiskInfo
                {
                    Number = number,
                    Model = S(d["FriendlyName"]).Trim(),
                    Bus = BusText(I(d["BusType"])),
                    Style = style == 1 ? "MBR" : style == 2 ? "GPT" : "RAW",
                    Size = L(d["Size"]),
                    Health = HealthText(d["HealthStatus"]),
                    IsOffline = B(d["IsOffline"]),
                    IsReadOnly = B(d["IsReadOnly"]),
                    IsBoot = B(d["IsBoot"]),
                    IsSystem = B(d["IsSystem"]),
                };

                List<ManagementObject> parts;
                partsByDisk.TryGetValue(number, out parts);
                foreach (var p in parts ?? new List<ManagementObject>())
                    disk.Segments.Add(ReadPartition(disk, p, volumes));

                if (disk.Segments.Any(s => s.TypeName.StartsWith("Dynamic")))
                    disk.LockReason = "dynamic disk (not supported)";
                else if (disk.Segments.Any(s => s.TypeName.StartsWith("Storage Spaces")))
                    disk.LockReason = "part of a storage pool";
                else if (disk.Style != "RAW" && disk.Segments.Count == 0 && L(d["AllocatedSize"]) > 64 * Fmt.MB)
                    disk.LockReason = "partitions could not be read";

                disk.Normalize();
                disks.Add(disk);
            }
            return disks.OrderBy(x => x.Number).ToList();
        }

        static Segment ReadPartition(DiskInfo disk, ManagementObject p, Dictionary<string, ManagementObject> volumes)
        {
            var seg = new Segment
            {
                DiskNumber = disk.Number,
                PartitionNumber = (uint)I(p["PartitionNumber"]),
                Offset = L(p["Offset"]),
                Size = L(p["Size"]),
                Letter = Letter(p["DriveLetter"]),
                IsBoot = B(p["IsBoot"]),
                IsSystem = B(p["IsSystem"]),
                IsActive = B(p["IsActive"]),
                IsHidden = B(p["IsHidden"]),
            };

            ManagementObject vol = null;
            if (p["AccessPaths"] is string[] paths)
            {
                foreach (var ap in paths)
                {
                    if (ap != null && volumes.TryGetValue(ap, out vol)) { seg.VolumePath = ap; break; }
                }
            }
            if (vol != null)
            {
                seg.Label = S(vol["FileSystemLabel"]);
                seg.FileSystem = S(vol["FileSystem"]);
                if (seg.FileSystem.Length == 0) seg.FileSystem = "RAW";
                seg.Health = HealthText(vol["HealthStatus"]);
                long vs = L(vol["Size"]);
                if (vs > 0) { seg.VolumeSize = vs; seg.FreeBytes = L(vol["SizeRemaining"]); }
                if (!seg.Letter.HasValue) seg.Letter = Letter(vol["DriveLetter"]);
            }

            if (disk.Style == "GPT") ClassifyGpt(seg, NormGuid(S(p["GptType"])), vol != null);
            else ClassifyMbr(seg, I(p["MbrType"]), vol != null);
            if (seg.IsSystem && seg.Kind != SegmentKind.System) { seg.Kind = SegmentKind.System; seg.TypeName = "System"; }
            return seg;
        }

        static void ClassifyGpt(Segment s, string type, bool hasVolume)
        {
            switch (type)
            {
                case GptBasic: s.Kind = SegmentKind.Data; s.TypeName = "Basic data"; break;
                case GptEfi: s.Kind = SegmentKind.System; s.TypeName = "EFI System"; break;
                case GptMsr: s.Kind = SegmentKind.Reserved; s.TypeName = "MSR (Reserved)"; break;
                case GptRecovery: s.Kind = SegmentKind.Recovery; s.TypeName = "Recovery"; break;
                case GptLdmMeta: s.Kind = SegmentKind.Foreign; s.TypeName = "Dynamic (LDM metadata)"; break;
                case GptLdmData: s.Kind = SegmentKind.Foreign; s.TypeName = "Dynamic (LDM data)"; break;
                case GptLinuxFs: s.Kind = SegmentKind.Foreign; s.TypeName = "Linux filesystem"; break;
                case GptLinuxHome: s.Kind = SegmentKind.Foreign; s.TypeName = "Linux /home"; break;
                case GptLinuxSwap: s.Kind = SegmentKind.Foreign; s.TypeName = "Linux swap"; break;
                case GptLinuxLvm: s.Kind = SegmentKind.Foreign; s.TypeName = "Linux LVM"; break;
                case GptBiosBoot: s.Kind = SegmentKind.Foreign; s.TypeName = "BIOS boot"; break;
                case GptStorageSpaces: s.Kind = SegmentKind.Foreign; s.TypeName = "Storage Spaces"; break;
                default:
                    s.Kind = hasVolume ? SegmentKind.Data : SegmentKind.Foreign;
                    s.TypeName = hasVolume ? "Data" : "Unknown type";
                    break;
            }
            if (s.Kind == SegmentKind.Foreign && s.FileSystem == "") s.FileSystem = "Not readable by Windows";
        }

        static void ClassifyMbr(Segment s, int type, bool hasVolume)
        {
            switch (type)
            {
                case 0x07: case 0x0B: case 0x0C: case 0x06: case 0x0E: case 0x01: case 0x04:
                    s.Kind = SegmentKind.Data; s.TypeName = "Primary"; break;
                case 0x27: s.Kind = SegmentKind.Recovery; s.TypeName = "Recovery"; break;
                case 0xEF: s.Kind = SegmentKind.System; s.TypeName = "EFI System"; break;
                case 0x42: s.Kind = SegmentKind.Foreign; s.TypeName = "Dynamic (LDM)"; break;
                case 0x83: s.Kind = SegmentKind.Foreign; s.TypeName = "Linux filesystem"; break;
                case 0x82: s.Kind = SegmentKind.Foreign; s.TypeName = "Linux swap"; break;
                case 0x8E: s.Kind = SegmentKind.Foreign; s.TypeName = "Linux LVM"; break;
                case 0x05: case 0x0F: s.Kind = SegmentKind.Foreign; s.TypeName = "Extended"; break;
                default:
                    s.Kind = hasVolume ? SegmentKind.Data : SegmentKind.Foreign;
                    s.TypeName = hasVolume ? "Primary" : $"Unknown (0x{type:X2})";
                    break;
            }
            if (s.Kind == SegmentKind.Foreign && s.FileSystem == "") s.FileSystem = "Not readable by Windows";
        }

        // ------------------------------------------------------------------ helpers for changes

        static ManagementBaseObject Invoke(ManagementObject obj, string method, string what, Action<ManagementBaseObject> setup = null)
        {
            ManagementBaseObject inParams = null;
            try { inParams = obj.GetMethodParameters(method); } catch (ManagementException) { }
            if (inParams != null) setup?.Invoke(inParams);
            var outParams = obj.InvokeMethod(method, inParams, null);
            uint rv = outParams?["ReturnValue"] == null ? 0u : Convert.ToUInt32(outParams["ReturnValue"]);
            if (rv != 0)
            {
                string ext = null;
                try { ext = outParams["ExtendedStatus"] as string; } catch { }
                throw new StorageException($"{what} failed: {ErrorText(rv, ext)}");
            }
            return outParams;
        }

        static string ErrorText(uint code, string extended)
        {
            if (!string.IsNullOrEmpty(extended))
            {
                var m = Regex.Match(extended, "Message\\s*=\\s*\"((?:[^\"\\\\]|\\\\.)*)\"");
                if (m.Success && m.Groups[1].Value.Trim().Length > 0)
                    return m.Groups[1].Value.Replace("\\\"", "\"").Replace("\\\\", "\\").Trim() + $" (code {code})";
            }
            switch (code)
            {
                case 1: return "Not supported (code 1)";
                case 2: return "Unspecified error (code 2)";
                case 3: return "Timed out (code 3)";
                case 4: return "Failed (code 4)";
                case 5: return "Invalid parameter (code 5)";
                case 40001: return "Access denied (code 40001)";
                case 40002: return "Not enough resources (code 40002)";
                case 41000: return "The disk isn't initialized yet (code 41000)";
                case 41001: return "The disk is already initialized (code 41001)";
                default: return $"Windows returned error code {code}";
            }
        }

        static ManagementObject FindDisk(ManagementScope scope, int number)
        {
            var d = Query(scope, $"SELECT * FROM MSFT_Disk WHERE Number = {number}").FirstOrDefault();
            if (d == null) throw new StorageException($"Disk {number} was not found.");
            return d;
        }

        static ManagementObject FindPartition(ManagementScope scope, int disk, long offset)
        {
            var p = Query(scope, $"SELECT * FROM MSFT_Partition WHERE DiskNumber = {disk}")
                .FirstOrDefault(x => L(x["Offset"]) == offset);
            if (p == null) throw new StorageException($"The partition at offset {Fmt.Size(offset)} on disk {disk} was not found.");
            return p;
        }

        /// <summary>Finds the volume on a partition. A new partition's volume can take a moment to appear.</summary>
        static ManagementObject FindVolume(ManagementScope scope, int disk, long offset)
        {
            for (int attempt = 0; attempt < 20; attempt++)
            {
                var part = FindPartition(scope, disk, offset);
                if (part["AccessPaths"] is string[] paths && paths.Length > 0)
                {
                    var vols = Query(scope, "SELECT * FROM MSFT_Volume");
                    foreach (var ap in paths)
                    {
                        var v = vols.FirstOrDefault(x => string.Equals(S(x["Path"]), ap, StringComparison.OrdinalIgnoreCase));
                        if (v != null) return v;
                    }
                }
                Thread.Sleep(500);
            }
            throw new StorageException("Windows did not create a volume for this partition.");
        }

        // ------------------------------------------------------------------ changes

        public (long Min, long Max) GetSupportedSize(int disk, long offset)
        {
            var scope = Connect(StorageNs);
            var part = FindPartition(scope, disk, offset);
            var o = Invoke(part, "GetSupportedSize", "Checking supported sizes");
            return (L(o["SizeMin"]), L(o["SizeMax"]));
        }

        static char? CurrentLetter(ManagementScope scope, int disk, long offset) => Letter(FindPartition(scope, disk, offset)["DriveLetter"]);

        /// <summary>
        /// Assigns or removes a drive letter. Uses Win32_Volume (what mountvol and Disk Management use),
        /// retrying while a freshly created volume settles, then falls back to partition access paths.
        /// </summary>
        public void SetLetter(int disk, long offset, char? newLetter)
        {
            var scope = Connect(StorageNs);
            if (CurrentLetter(scope, disk, offset) == newLetter) return;

            Exception last = null;
            for (int attempt = 0; attempt < 5; attempt++)
            {
                try
                {
                    string path = S(FindVolume(scope, disk, offset)["Path"]);
                    var cim = Connect(CimV2Ns);
                    var vol = Query(cim, "SELECT * FROM Win32_Volume")
                        .FirstOrDefault(v => string.Equals(S(v["DeviceID"]), path, StringComparison.OrdinalIgnoreCase));
                    if (vol == null) throw new StorageException("Windows hasn't registered the volume yet.");
                    vol["DriveLetter"] = newLetter.HasValue ? newLetter + ":" : null;
                    vol.Put();
                    for (int i = 0; i < 10; i++)
                    {
                        if (CurrentLetter(scope, disk, offset) == newLetter) return;
                        Thread.Sleep(300);
                    }
                }
                catch (Exception ex) { last = ex; }
                Thread.Sleep(1000);
            }

            try
            {
                var part = FindPartition(scope, disk, offset);
                var current = Letter(part["DriveLetter"]);
                if (current.HasValue)
                {
                    Invoke(part, "RemoveAccessPath", $"Removing {current}:", p => p["AccessPath"] = current + ":\\");
                    part = FindPartition(scope, disk, offset);
                }
                if (newLetter.HasValue)
                {
                    Invoke(part, "AddAccessPath", $"Assigning {newLetter}:", p =>
                    {
                        p["AccessPath"] = newLetter + ":\\";
                        p["AssignDriveLetter"] = false;
                    });
                }
                if (CurrentLetter(scope, disk, offset) == newLetter) return;
            }
            catch (Exception ex) { last = ex; }

            string what = newLetter.HasValue ? $"assign {newLetter}:" : "remove the drive letter";
            string hint = newLetter.HasValue
                ? " Windows may still be holding this letter for a drive that was removed - try a different letter."
                : "";
            throw new StorageException($"Couldn't {what}: {last?.Message ?? "Windows didn't apply the change."}{hint}");
        }

        public void SetLabel(int disk, long offset, string label)
        {
            var scope = Connect(StorageNs);
            string path = S(FindVolume(scope, disk, offset)["Path"]);
            var cim = Connect(CimV2Ns);
            var vol = Query(cim, "SELECT * FROM Win32_Volume")
                .FirstOrDefault(v => string.Equals(S(v["DeviceID"]), path, StringComparison.OrdinalIgnoreCase));
            if (vol == null) throw new StorageException("Could not find the volume to rename.");
            vol["Label"] = label ?? "";
            vol.Put();
        }

        public void Format(int disk, long offset, string fileSystem, string label, bool quick)
        {
            var scope = Connect(StorageNs);
            var vol = FindVolume(scope, disk, offset);
            Invoke(vol, "Format", "Format", p =>
            {
                p["FileSystem"] = fileSystem;
                p["FileSystemLabel"] = label ?? "";
                p["Full"] = !quick;
                p["Force"] = true;
            });
        }

        public void Resize(int disk, long offset, long size)
        {
            var scope = Connect(StorageNs);
            var part = FindPartition(scope, disk, offset);
            Invoke(part, "Resize", "Resize", p => p["Size"] = (ulong)size);
        }

        public void Delete(int disk, long offset)
        {
            var scope = Connect(StorageNs);
            var part = FindPartition(scope, disk, offset);
            Invoke(part, "DeleteObject", "Delete partition");
        }

        /// <summary>Creates a partition and returns the offset Windows actually used.</summary>
        public long CreatePartition(int disk, long offset, long size)
        {
            var scope = Connect(StorageNs);
            var d = FindDisk(scope, disk);

            // The real layout can differ slightly from the preview (Windows adds a Reserved partition when it
            // initializes a GPT disk, for example). Move the new partition past anything in the way, and trim it
            // to fit, as long as that only costs a little space.
            var taken = Query(scope, $"SELECT * FROM MSFT_Partition WHERE DiskNumber = {disk}")
                .Select(p => new { Start = L(p["Offset"]), End = L(p["Offset"]) + L(p["Size"]) })
                .OrderBy(p => p.Start).ToList();
            long start = offset, end = offset + size;
            for (int pass = 0; pass < 8; pass++)
            {
                bool moved = false;
                foreach (var t in taken)
                {
                    if (t.Start >= end || t.End <= start) continue;           // no overlap
                    if (t.Start <= start) start = (t.End + Fmt.MB - 1) / Fmt.MB * Fmt.MB;
                    else end = t.Start;
                    moved = true;
                }
                if (!moved) break;
            }
            long fitted = (end - start) / Fmt.MB * Fmt.MB;
            if (fitted < size - 64 * Fmt.MB || fitted < 8 * Fmt.MB)
                throw new StorageException($"Create partition failed: another partition already uses part of that space (only {Fmt.Size(Math.Max(0, fitted))} is free there).");
            offset = start;
            size = fitted;

            var o = Invoke(d, "CreatePartition", "Create partition", p =>
            {
                p["Offset"] = (ulong)offset;
                p["Size"] = (ulong)size;
                p["AssignDriveLetter"] = false;   // the letter (if any) is set explicitly afterwards
            });
            if (o["CreatedPartition"] is ManagementBaseObject created && created["Offset"] != null)
                return L(created["Offset"]);
            return offset;
        }

        public void Initialize(int disk, string style)
        {
            var scope = Connect(StorageNs);
            var d = FindDisk(scope, disk);
            int want = style == "MBR" ? 1 : 2;
            int current = I(d["PartitionStyle"]);
            // After a clean, Windows often leaves removable drives (USB sticks, SD cards) initialized as they were.
            if (current == want) return;
            if (current != 0)
                throw new StorageException($"Initialize disk failed: Windows kept this disk as {(current == 1 ? "MBR" : "GPT")} after cleaning it " +
                                           $"(it does this for many USB drives), so it can't be switched to {style} here. The disk is empty and ready for new partitions.");
            Invoke(d, "Initialize", "Initialize disk", p => p["PartitionStyle"] = (ushort)want);
        }

        /// <summary>Removes every partition (including OEM/recovery) and leaves the disk uninitialized (RAW).</summary>
        public void Clean(int disk)
        {
            var scope = Connect(StorageNs);
            var d = FindDisk(scope, disk);
            if (B(d["IsBoot"]) || B(d["IsSystem"])) throw new StorageException("The Windows disk can't be cleaned.");
            Invoke(d, "Clear", "Clean disk", p =>
            {
                p["RemoveData"] = true;
                p["RemoveOEM"] = true;
                p["ZeroOutEntireDisk"] = false;
            });
        }

        // ------------------------------------------------------------------ details & health

        static void Row(List<KeyValuePair<string, string>> rows, string name, string value)
        {
            if (!string.IsNullOrWhiteSpace(value)) rows.Add(new KeyValuePair<string, string>(name, value.Trim()));
        }

        static bool Has(ManagementBaseObject o, string prop)
        {
            try { return o[prop] != null; } catch (ManagementException) { return false; }
        }

        static ManagementObject FindPhysicalDisk(ManagementScope scope, int disk) =>
            Query(scope, "SELECT * FROM MSFT_PhysicalDisk").FirstOrDefault(p => S(p["DeviceId"]) == disk.ToString());

        /// <summary>Identity and layout facts about a disk. Works without administrator rights.</summary>
        public List<KeyValuePair<string, string>> GetDiskDetails(int disk)
        {
            var scope = Connect(StorageNs);
            var d = FindDisk(scope, disk);
            var pd = FindPhysicalDisk(scope, disk);
            var rows = new List<KeyValuePair<string, string>>();

            Row(rows, "Model", S(d["FriendlyName"]));
            Row(rows, "Manufacturer", S(d["Manufacturer"]));
            string serial = S(d["SerialNumber"]);
            if (serial.Length == 0 && pd != null) serial = S(pd["SerialNumber"]);
            Row(rows, "Serial number", serial);
            string fw = S(d["FirmwareVersion"]);
            if (fw.Length == 0 && pd != null) fw = S(pd["FirmwareVersion"]);
            Row(rows, "Firmware", fw);
            Row(rows, "Bus", BusText(I(d["BusType"])));

            if (pd != null)
            {
                string media;
                switch (I(pd["MediaType"]))
                {
                    case 3: media = "Hard disk (HDD)"; break;
                    case 4: media = "Solid-state drive (SSD)"; break;
                    case 5: media = "Storage-class memory"; break;
                    default: media = ""; break;
                }
                if (Has(pd, "SpindleSpeed"))
                {
                    long rpm = L(pd["SpindleSpeed"]);
                    if (rpm > 0 && rpm < 100000) media += $", {rpm} RPM";
                }
                Row(rows, "Type", media);
            }

            long size = L(d["Size"]);
            Row(rows, "Capacity", $"{Fmt.Size(size)} ({size:N0} bytes)");
            int style = I(d["PartitionStyle"]);
            Row(rows, "Partition style", style == 1 ? "MBR" : style == 2 ? "GPT" : "Not initialized");
            if (style == 2) Row(rows, "Disk GUID", S(d["Guid"]));
            if (style == 1 && Has(d, "Signature")) Row(rows, "Disk signature", L(d["Signature"]).ToString("X8"));
            Row(rows, "Partitions", I(d["NumberOfPartitions"]).ToString());
            long logical = L(d["LogicalSectorSize"]), physical = L(d["PhysicalSectorSize"]);
            if (logical > 0) Row(rows, "Sector size", physical > 0 && physical != logical
                ? $"{logical} bytes logical, {physical} bytes physical" : $"{logical} bytes");
            Row(rows, "Location", S(d["Location"]));
            Row(rows, "Health", HealthText(d["HealthStatus"]));
            return rows;
        }

        /// <summary>
        /// The drive's health counters (temperature, wear, power-on hours, errors).
        /// Windows usually only shares these with administrators.
        /// </summary>
        public List<KeyValuePair<string, string>> GetReliability(int disk)
        {
            var scope = Connect(StorageNs);
            var pd = FindPhysicalDisk(scope, disk);
            if (pd == null) throw new StorageException("Windows doesn't list this disk as a physical drive.");
            var rc = pd.GetRelated("MSFT_StorageReliabilityCounter").Cast<ManagementObject>().FirstOrDefault();
            if (rc == null) throw new StorageException("This drive doesn't report health counters to Windows (common for USB drives).");

            var rows = new List<KeyValuePair<string, string>>();
            Func<string, long?> get = name => Has(rc, name) ? L(rc[name]) : (long?)null;

            var temp = get("Temperature");
            var tempMax = get("TemperatureMax");
            if (temp.HasValue && temp > 0)
                Row(rows, "Temperature", $"{temp} °C" + (tempMax.HasValue && tempMax > 0 ? $" (limit {tempMax} °C)" : ""));
            var wear = get("Wear");
            if (wear.HasValue) Row(rows, "Wear", $"{wear}% of rated life used");
            var hours = get("PowerOnHours");
            if (hours.HasValue) Row(rows, "Powered on", $"{hours:N0} hours (about {hours / 24.0:N0} days)");
            var starts = get("StartStopCycleCount");
            if (starts.HasValue) Row(rows, "Start/stop cycles", $"{starts:N0}");
            var loads = get("LoadUnloadCycleCount");
            if (loads.HasValue) Row(rows, "Head load/unload cycles", $"{loads:N0}");

            Action<string, string, string, string> errors = (label, total, corrected, uncorrected) =>
            {
                var t = get(total); var c = get(corrected); var u = get(uncorrected);
                if (!t.HasValue && !u.HasValue) return;
                var parts = new List<string>();
                if (t.HasValue) parts.Add($"{t:N0} total");
                if (c.HasValue) parts.Add($"{c:N0} corrected");
                if (u.HasValue) parts.Add($"{u:N0} uncorrected");
                Row(rows, label, string.Join(", ", parts));
            };
            errors("Read errors", "ReadErrorsTotal", "ReadErrorsCorrected", "ReadErrorsUncorrected");
            errors("Write errors", "WriteErrorsTotal", "WriteErrorsCorrected", "WriteErrorsUncorrected");

            var readLat = get("ReadLatencyMax");
            if (readLat.HasValue && readLat > 0) Row(rows, "Slowest read", $"{readLat:N0} ms");
            var writeLat = get("WriteLatencyMax");
            if (writeLat.HasValue && writeLat > 0) Row(rows, "Slowest write", $"{writeLat:N0} ms");
            Row(rows, "Manufactured", Has(rc, "ManufactureDate") ? S(rc["ManufactureDate"]) : "");

            if (rows.Count == 0) throw new StorageException("This drive reports no health counters to Windows.");
            return rows;
        }

        // ------------------------------------------------------------------ eject

        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Locate_DevNodeW(out uint devInst, string deviceId, int flags);
        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_Parent(out uint parent, uint devInst, int flags);
        [DllImport("cfgmgr32.dll")]
        static extern int CM_Get_DevNode_Status(out uint status, out uint problem, uint devInst, int flags);
        [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
        static extern int CM_Request_Device_EjectW(uint devInst, out int vetoType, [Out] char[] vetoName, int nameLength, int flags);
        const uint DN_REMOVABLE = 0x00004000;

        [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
        static extern Microsoft.Win32.SafeHandles.SafeFileHandle CreateFileW(string name, uint access, uint share, IntPtr security,
                                                                             uint disposition, uint flags, IntPtr template);
        [DllImport("kernel32.dll", SetLastError = true)]
        static extern bool DeviceIoControl(Microsoft.Win32.SafeHandles.SafeFileHandle device, uint code, IntPtr inBuffer, int inSize,
                                           IntPtr outBuffer, int outSize, out int returned, IntPtr overlapped);
        const uint FSCTL_LOCK_VOLUME = 0x00090018;
        const uint FSCTL_DISMOUNT_VOLUME = 0x00090020;

        /// <summary>
        /// Flushes, locks and dismounts the disk's volumes, like File Explorer does before an eject.
        /// Returns the handles (keep them open until the eject is done) and the names of volumes still in use.
        /// </summary>
        List<Microsoft.Win32.SafeHandles.SafeFileHandle> LockVolumes(int disk, List<string> busy)
        {
            var held = new List<Microsoft.Win32.SafeHandles.SafeFileHandle>();
            var scope = Connect(StorageNs);
            var volumes = Query(scope, "SELECT * FROM MSFT_Volume").ToList();
            foreach (var part in Query(scope, $"SELECT * FROM MSFT_Partition WHERE DiskNumber = {disk}"))
            {
                if (!(part["AccessPaths"] is string[] paths)) continue;
                string guidPath = paths.FirstOrDefault(p => p != null && p.StartsWith(@"\\?\Volume{", StringComparison.OrdinalIgnoreCase));
                if (guidPath == null) continue;
                var vol = volumes.FirstOrDefault(v => string.Equals(S(v["Path"]), guidPath, StringComparison.OrdinalIgnoreCase));
                string name = vol != null ? VolumeName(vol) : "a volume";

                var h = CreateFileW(guidPath.TrimEnd('\\'), 0xC0000000 /* read|write */, 3 /* share read|write */, IntPtr.Zero, 3 /* open existing */, 0, IntPtr.Zero);
                if (h.IsInvalid) { h.Dispose(); continue; }   // no rights to lock (not admin) - let Windows decide
                bool locked = false;
                for (int i = 0; i < 5 && !locked; i++)
                {
                    locked = DeviceIoControl(h, FSCTL_LOCK_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                    if (!locked) Thread.Sleep(400);
                }
                if (locked)
                {
                    DeviceIoControl(h, FSCTL_DISMOUNT_VOLUME, IntPtr.Zero, 0, IntPtr.Zero, 0, out _, IntPtr.Zero);
                    held.Add(h);
                }
                else
                {
                    busy.Add(name);
                    h.Dispose();
                }
            }
            return held;
        }

        /// <summary>Safely removes a USB drive or card, like "Eject" in File Explorer.</summary>
        public void Eject(int disk)
        {
            var cim = Connect(CimV2Ns);
            var drive = Query(cim, $"SELECT * FROM Win32_DiskDrive WHERE Index = {disk}").FirstOrDefault();
            if (drive == null) throw new StorageException($"Disk {disk} was not found.");
            string pnp = S(drive["PNPDeviceID"]);
            if (CM_Locate_DevNodeW(out uint node, pnp, 0) != 0) throw new StorageException("Windows couldn't find the device to eject.");

            // Walk up from the disk to the device that can actually be removed (the USB stick or card reader).
            uint target = node;
            for (int i = 0; i < 5; i++)
            {
                if (CM_Get_DevNode_Status(out uint status, out _, target, 0) == 0 && (status & DN_REMOVABLE) != 0) break;
                if (CM_Get_Parent(out uint parent, target, 0) != 0) break;
                target = parent;
            }

            var busy = new List<string>();
            var held = LockVolumes(disk, busy);
            int result = 0, veto = 0;
            string who = "";
            try
            {
                // A freshly plugged-in drive can be briefly busy (antivirus, indexing): try a few times.
                for (int attempt = 0; attempt < 4; attempt++)
                {
                    var buffer = new char[512];
                    result = CM_Request_Device_EjectW(target, out veto, buffer, buffer.Length, 0);
                    if (result == 0 && veto == 0) return;
                    int end = Array.IndexOf(buffer, '\0');
                    who = new string(buffer, 0, end < 0 ? buffer.Length : end).Trim();
                    Thread.Sleep(800);
                }
            }
            finally
            {
                foreach (var h in held) h.Dispose();   // unlock if the eject didn't happen
            }

            if (busy.Count > 0)
                throw new StorageException($"Windows couldn't eject it because {string.Join(" and ", busy)} is still in use. " +
                                           "Close any File Explorer windows, programs or files open on it, then try again.");
            switch (veto)
            {
                case 2: case 3: case 4: case 5: case 6:
                    throw new StorageException("Windows couldn't eject it because something is still using the drive " +
                                               "(an open File Explorer window, a program, or antivirus scanning it). Close those and try again.");
                case 12:
                    throw new StorageException("Windows needs administrator rights to eject this device.");
                default:
                    throw new StorageException($"Windows refused to eject the device (reason {veto}, code {result})." + (who.Length > 0 ? $" Blocked by: {who}" : ""));
            }
        }

        // ------------------------------------------------------------------ convert MBR <-> GPT

        /// <summary>Converts an empty disk (nothing on it but a Reserved partition) to another partition style.</summary>
        public void ConvertStyle(int disk, string style)
        {
            int want = style == "MBR" ? 1 : 2;
            var scope = Connect(StorageNs);
            var d = FindDisk(scope, disk);
            if (I(d["PartitionStyle"]) == want) return;
            if (B(d["IsBoot"]) || B(d["IsSystem"])) throw new StorageException("The Windows disk can't be converted.");

            var leftovers = Query(scope, $"SELECT * FROM MSFT_Partition WHERE DiskNumber = {disk}")
                .Where(p => NormGuid(S(p["GptType"])) != GptMsr).ToList();
            if (leftovers.Count > 0) throw new StorageException("Convert failed: the disk isn't empty. Delete its partitions first.");

            // Remove the partition table (and the Reserved partition), then initialize in the new style.
            try { Invoke(d, "Clear", "Clear disk", p => { p["RemoveData"] = true; p["RemoveOEM"] = true; p["ZeroOutEntireDisk"] = false; }); }
            catch (StorageException) { /* nothing to clear - fine */ }

            d = FindDisk(scope, disk);
            int now = I(d["PartitionStyle"]);
            if (now == 0)
            {
                Invoke(d, "Initialize", "Initialize disk", p => p["PartitionStyle"] = (ushort)want);
                return;
            }
            if (now == want) return;

            // Windows kept the old table (common on USB drives). diskpart can convert an empty disk in place.
            RunDiskpart($"select disk {disk}\r\nclean\r\nconvert {style.ToLowerInvariant()}\r\n");
            d = FindDisk(scope, disk);
            if (I(d["PartitionStyle"]) != want)
                throw new StorageException($"Convert failed: Windows still reports the disk as {(I(d["PartitionStyle"]) == 1 ? "MBR" : "GPT")}.");
        }

        static void RunDiskpart(string script)
        {
            string exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                !Environment.Is64BitProcess && Environment.Is64BitOperatingSystem ? "Sysnative" : "System32", "diskpart.exe");
            string file = Path.Combine(Path.GetTempPath(), "qdm-" + Guid.NewGuid().ToString("N") + ".txt");
            File.WriteAllText(file, script, Encoding.ASCII);
            try
            {
                var psi = new ProcessStartInfo(exe, $"/s \"{file}\"")
                {
                    UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, RedirectStandardError = true,
                };
                using (var p = Process.Start(psi))
                {
                    string output = p.StandardOutput.ReadToEnd();
                    if (!p.WaitForExit(10 * 60 * 1000)) { try { p.Kill(); } catch { } throw new StorageException("diskpart didn't finish within 10 minutes."); }
                    if (p.ExitCode != 0)
                    {
                        var last = output.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).Reverse().Take(2).Reverse();
                        throw new StorageException("diskpart couldn't convert the disk: " + string.Join(" ", last));
                    }
                }
            }
            finally { try { File.Delete(file); } catch { } }
        }

        // ------------------------------------------------------------------ check & optimize

        static string VolumeName(ManagementObject vol)
        {
            var letter = Letter(vol["DriveLetter"]);
            string label = S(vol["FileSystemLabel"]);
            string name = string.Join(" ", new[] { letter.HasValue ? letter + ":" : "", label }.Where(x => x.Length > 0));
            return name.Length > 0 ? name : "The volume";
        }

        /// <summary>Read-only error scan, like "chkdsk /scan". Returns a plain-language result.</summary>
        public string CheckVolume(int disk, long offset)
        {
            var scope = Connect(StorageNs);
            var vol = FindVolume(scope, disk, offset);
            string name = VolumeName(vol);
            var o = Invoke(vol, "Repair", "Error scan", p =>
            {
                p["Scan"] = true;
                p["OfflineScanAndFix"] = false;
                p["SpotFix"] = false;
            });
            uint output = o?["Output"] == null ? 0u : Convert.ToUInt32(o["Output"]);
            string health = HealthText(FindVolume(scope, disk, offset)["HealthStatus"]);
            if (output == 0)
                return $"{name}: no errors found." + (health.Length > 0 && health != "Healthy" ? $" Windows still reports its health as {health}." : "");
            var letter = Letter(vol["DriveLetter"]);
            return $"{name}: Windows found problems (scan result {output}, health: {health}). Fixing them takes the volume offline briefly. " +
                   (letter.HasValue ? $"Run \"chkdsk {letter}: /f\" in an administrator terminal" : "Run chkdsk with /f on it") +
                   " when nothing is using the drive.";
        }

        /// <summary>TRIM for SSDs, defragment for hard disks. Returns what was done.</summary>
        public string OptimizeVolume(int disk, long offset)
        {
            var scope = Connect(StorageNs);
            var vol = FindVolume(scope, disk, offset);
            string name = VolumeName(vol);
            var pd = FindPhysicalDisk(scope, disk);
            int media = pd == null ? 0 : I(pd["MediaType"]);
            Invoke(vol, "Optimize", "Optimize", p =>
            {
                if (media == 4) p["ReTrim"] = true;        // SSD
                else if (media == 3) p["Defrag"] = true;   // HDD
                // otherwise let Windows choose what suits the drive
            });
            return media == 4 ? $"{name}: TRIM sent, so the SSD knows which space is free."
                 : media == 3 ? $"{name}: defragmented."
                 : $"{name}: optimized.";
        }

        public void SetOnline(int disk, bool online)
        {
            var scope = Connect(StorageNs);
            var d = FindDisk(scope, disk);
            if (online)
            {
                Invoke(d, "Online", "Bring disk online");
                try
                {
                    d = FindDisk(scope, disk);
                    if (B(d["IsReadOnly"])) Invoke(d, "SetAttributes", "Clear read-only", p => p["IsReadOnly"] = false);
                }
                catch (StorageException) { /* still online, just read-only */ }
            }
            else
            {
                Invoke(d, "Offline", "Take disk offline");
            }
        }
    }
}
