using System.Collections.Generic;
using System.Linq;

namespace QuickDiskManager.Storage
{
    public enum SegmentKind { Data, System, Recovery, Reserved, Foreign, Unallocated }

    public static class Fmt
    {
        public const long MB = 1024L * 1024;
        public const long GB = MB * 1024;
        public const long TB = GB * 1024;

        public static string Size(long bytes)
        {
            if (bytes >= TB) return (bytes / (double)TB).ToString("0.00") + " TB";
            if (bytes >= GB) return (bytes / (double)GB).ToString("0.0") + " GB";
            if (bytes >= MB) return (bytes / (double)MB).ToString("0") + " MB";
            return (bytes / 1024.0).ToString("0") + " KB";
        }
    }

    /// <summary>A partition or a block of unallocated space on a disk.</summary>
    public sealed class Segment
    {
        public SegmentKind Kind { get; set; }
        public int DiskNumber { get; set; }
        public uint PartitionNumber { get; set; }
        public long Offset { get; set; }
        public long Size { get; set; }
        public char? Letter { get; set; }
        public string Label { get; set; } = "";
        public string FileSystem { get; set; } = "";
        public long? VolumeSize { get; set; }
        public long? FreeBytes { get; set; }
        public string Health { get; set; } = "";
        public string TypeName { get; set; } = "";
        public bool IsBoot { get; set; }
        public bool IsSystem { get; set; }
        public bool IsActive { get; set; }
        public bool IsHidden { get; set; }
        public string VolumePath { get; set; }

        /// <summary>Created by a queued operation; does not exist on disk yet.</summary>
        public bool IsPendingNew { get; set; }
        /// <summary>Short note on what queued operations change here.</summary>
        public string PendingNote { get; set; } = "";

        public bool IsFree => Kind == SegmentKind.Unallocated;
        public bool IsProtected => IsBoot || IsSystem;
        public long End => Offset + Size;
        public bool HasFileSystem => !string.IsNullOrEmpty(FileSystem) && FileSystem != "RAW";

        public string LetterText => Letter.HasValue ? Letter.Value + ":" : "";
        public string SizeText => Fmt.Size(Size);
        public string FreeText => FreeBytes.HasValue && VolumeSize.HasValue && VolumeSize > 0
            ? $"{Fmt.Size(FreeBytes.Value)} ({FreeBytes.Value * 100.0 / VolumeSize.Value:0}%)" : "";
        public double UsedFraction => FreeBytes.HasValue && VolumeSize.HasValue && VolumeSize > 0
            ? 1.0 - (double)FreeBytes.Value / VolumeSize.Value : 0;
        public string Flags
        {
            get
            {
                var f = new List<string>();
                if (IsBoot) f.Add("Boot");
                if (IsSystem) f.Add("System");
                if (IsActive) f.Add("Active");
                if (IsHidden) f.Add("Hidden");
                return string.Join(", ", f);
            }
        }
        public string DisplayName
        {
            get
            {
                var name = string.Join(" ", new[] { LetterText, Label }.Where(s => !string.IsNullOrEmpty(s)));
                return string.IsNullOrEmpty(name) ? TypeName : name;
            }
        }

        public Segment Clone() => (Segment)MemberwiseClone();

        public static Segment Free(int disk, long offset, long size, string type = "Unallocated") => new Segment
        {
            Kind = SegmentKind.Unallocated, DiskNumber = disk, Offset = offset, Size = size, TypeName = type
        };
    }

    public sealed class DiskInfo
    {
        public int Number { get; set; }
        public string Model { get; set; } = "";
        public string Bus { get; set; } = "";
        /// <summary>GPT, MBR or RAW (not initialized).</summary>
        public string Style { get; set; } = "";
        public long Size { get; set; }
        public string Health { get; set; } = "";
        public bool IsOffline { get; set; }
        public bool IsReadOnly { get; set; }
        public bool IsBoot { get; set; }
        public bool IsSystem { get; set; }
        /// <summary>When set, the disk can be viewed but not changed (dynamic disk, unreadable layout, ...).</summary>
        public string LockReason { get; set; }
        public List<Segment> Segments { get; set; } = new List<Segment>();
        public bool HasPending { get; set; }

        public bool IsLocked => LockReason != null || IsOffline || IsReadOnly;
        /// <summary>USB drives and memory cards, which can be ejected.</summary>
        public bool IsRemovable => Bus == "USB" || Bus == "SD" || Bus == "MMC";
        public string SizeText => Fmt.Size(Size);
        public string FreeText
        {
            get
            {
                long free = Segments.Where(s => s.IsFree).Sum(s => s.Size);
                return free > 0 ? Fmt.Size(free) : "-";
            }
        }
        public string StatusText
        {
            get
            {
                string s = IsOffline ? "Offline" : "Online";
                if (IsReadOnly) s += ", read-only";
                if (LockReason != null) s += " - " + LockReason;
                if (HasPending) s += "  (changes pending)";
                return s;
            }
        }
        public string Roles
        {
            get
            {
                var r = new List<string>();
                if (IsBoot) r.Add("Boot");
                if (IsSystem) r.Add("System");
                return string.Join(", ", r);
            }
        }
        public string Title => $"Disk {Number}  -  {Model}  ({SizeText}, {Style})";

        public DiskInfo Clone()
        {
            var d = (DiskInfo)MemberwiseClone();
            d.Segments = Segments.Select(s => s.Clone()).ToList();
            return d;
        }

        /// <summary>Gaps smaller than this are alignment slack, not usable free space.</summary>
        public const long MinGap = 16 * Fmt.MB;

        /// <summary>Rebuilds the unallocated blocks between partitions.</summary>
        public void Normalize()
        {
            var parts = Segments.Where(s => !s.IsFree).OrderBy(s => s.Offset).ToList();
            var list = new List<Segment>();
            if (Style == "RAW")
            {
                list.Add(Segment.Free(Number, 0, Size, "Not initialized"));
                Segments = list;
                return;
            }
            long cursor = Fmt.MB;
            long end = Size - Fmt.MB;
            foreach (var p in parts)
            {
                if (p.Offset - cursor >= MinGap) list.Add(Segment.Free(Number, cursor, p.Offset - cursor));
                list.Add(p);
                if (p.End > cursor) cursor = p.End;
            }
            if (end - cursor >= MinGap) list.Add(Segment.Free(Number, cursor, end - cursor));
            Segments = list;
        }
    }
}
