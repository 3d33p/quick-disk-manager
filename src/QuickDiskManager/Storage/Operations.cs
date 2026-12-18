using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Text;

namespace QuickDiskManager.Storage
{
    /// <summary>Carries state between operations while a queue is being applied.</summary>
    public sealed class ExecContext
    {
        // A new partition may land at a slightly different offset than requested;
        // later operations that target it are redirected here.
        readonly Dictionary<string, long> _moved = new Dictionary<string, long>();

        /// <summary>Results to show the user (error scan findings, optimize summaries...).</summary>
        public List<string> Messages { get; } = new List<string>();

        public long Resolve(int disk, long offset) =>
            _moved.TryGetValue(disk + ":" + offset, out var actual) ? actual : offset;

        public void Moved(int disk, long requested, long actual)
        {
            if (requested != actual) _moved[disk + ":" + requested] = actual;
        }
    }

    /// <summary>Text encoding used to hand queued operations to the elevated helper.</summary>
    public static class OpCodec
    {
        public static string Enc(string s) => Convert.ToBase64String(Encoding.UTF8.GetBytes(s ?? ""));
        public static string Dec(string s) => string.IsNullOrEmpty(s) ? "" : Encoding.UTF8.GetString(Convert.FromBase64String(s));
        public static string N(long v) => v.ToString(CultureInfo.InvariantCulture);
        public static long L(string s) => long.Parse(s, CultureInfo.InvariantCulture);
        public static string Ch(char? c) => c.HasValue ? c.Value.ToString() : "-";
        public static char? ToCh(string s) => s == "-" || string.IsNullOrEmpty(s) ? (char?)null : s[0];
    }

    /// <summary>
    /// A change the user queued. It is shown in the preview straight away (Apply)
    /// and only touches the disk when the queue is applied (Execute).
    /// Partitions are identified by disk number + offset, which stay stable across other changes.
    /// </summary>
    public abstract class PendingOp
    {
        protected PendingOp(int disk, long offset, string target)
        {
            DiskNumber = disk;
            Offset = offset;
            Target = target;
        }

        public int DiskNumber { get; }
        public long Offset { get; }
        /// <summary>Human-readable name of the partition at the time the change was queued.</summary>
        public string Target { get; }

        public abstract string Description { get; }
        public virtual bool Destructive => false;

        /// <summary>Applies the change to a preview copy of the disk.</summary>
        public abstract void Apply(DiskInfo disk);

        /// <summary>Makes the change for real.</summary>
        public abstract void Execute(StorageService svc, ExecContext ctx);

        protected Segment Find(DiskInfo disk)
        {
            var seg = disk.Segments.FirstOrDefault(s => !s.IsFree && s.Offset == Offset);
            if (seg == null) throw new InvalidOperationException("The partition this change refers to no longer exists.");
            return seg;
        }

        protected static void Note(Segment s, string note)
        {
            if (string.IsNullOrEmpty(s.PendingNote)) s.PendingNote = note;
            else if (!s.PendingNote.Contains(note)) s.PendingNote += ", " + note;
        }

        protected long Real(ExecContext ctx) => ctx.Resolve(DiskNumber, Offset);

        /// <summary>One line of text that <see cref="Decode"/> turns back into the same operation.</summary>
        public abstract string Encode();

        protected string Head(string code) => $"{code}|{DiskNumber}|{OpCodec.N(Offset)}|{OpCodec.Enc(Target)}";

        public static PendingOp Decode(string line)
        {
            var f = line.Trim().Split('|');
            int d = int.Parse(f[1], CultureInfo.InvariantCulture);
            switch (f[0])
            {
                case "L": return new LetterOp(d, OpCodec.L(f[2]), OpCodec.Dec(f[3]), OpCodec.ToCh(f[4]));
                case "N": return new LabelOp(d, OpCodec.L(f[2]), OpCodec.Dec(f[3]), OpCodec.Dec(f[4]));
                case "F": return new FormatOp(d, OpCodec.L(f[2]), OpCodec.Dec(f[3]), f[4], OpCodec.Dec(f[5]), f[6] == "1");
                case "R": return new ResizeOp(d, OpCodec.L(f[2]), OpCodec.Dec(f[3]), OpCodec.L(f[4]), OpCodec.L(f[5]));
                case "C": return new CreateOp(d, OpCodec.L(f[2]), OpCodec.L(f[4]), OpCodec.ToCh(f[5]), f[6] == "-" ? null : f[6], OpCodec.Dec(f[7]));
                case "D": return new DeleteOp(d, OpCodec.L(f[2]), OpCodec.Dec(f[3]));
                case "I": return new InitializeOp(d, f[4]);
                case "O": return new OnlineOp(d, f[4] == "1");
                case "X": return new CleanOp(d, OpCodec.Dec(f[3]));
                case "V": return new ConvertOp(d, OpCodec.Dec(f[3]), f[4]);
                case "K": return new CheckOp(d, OpCodec.L(f[2]), OpCodec.Dec(f[3]));
                case "Z": return new OptimizeOp(d, OpCodec.L(f[2]), OpCodec.Dec(f[3]));
                default: throw new FormatException("Unknown operation: " + f[0]);
            }
        }
    }

    public sealed class LetterOp : PendingOp
    {
        public char? NewLetter { get; }
        public LetterOp(int disk, long offset, string target, char? newLetter) : base(disk, offset, target) { NewLetter = newLetter; }

        public override string Description => NewLetter.HasValue
            ? $"Assign {NewLetter}: to {Target}"
            : $"Remove the drive letter from {Target}";

        public override void Apply(DiskInfo disk)
        {
            var s = Find(disk);
            s.Letter = NewLetter;
            Note(s, "letter");
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.SetLetter(DiskNumber, Real(ctx), NewLetter);
        public override string Encode() => $"{Head("L")}|{OpCodec.Ch(NewLetter)}";
    }

    public sealed class LabelOp : PendingOp
    {
        public string Label { get; }
        public LabelOp(int disk, long offset, string target, string label) : base(disk, offset, target) { Label = label; }

        public override string Description => $"Rename {Target} to \"{Label}\"";

        public override void Apply(DiskInfo disk)
        {
            var s = Find(disk);
            s.Label = Label;
            Note(s, "rename");
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.SetLabel(DiskNumber, Real(ctx), Label);
        public override string Encode() => $"{Head("N")}|{OpCodec.Enc(Label)}";
    }

    public sealed class FormatOp : PendingOp
    {
        public string FileSystem { get; }
        public string Label { get; }
        public bool Quick { get; }

        public FormatOp(int disk, long offset, string target, string fs, string label, bool quick) : base(disk, offset, target)
        {
            FileSystem = fs; Label = label; Quick = quick;
        }

        public override string Description => $"Format {Target} as {FileSystem}" + (string.IsNullOrEmpty(Label) ? "" : $" \"{Label}\"") + (Quick ? "" : " (full)");
        public override bool Destructive => true;

        public override void Apply(DiskInfo disk)
        {
            var s = Find(disk);
            s.FileSystem = FileSystem;
            s.Label = Label;
            s.FreeBytes = null;
            s.VolumeSize = null;
            s.Health = "";
            Note(s, "format");
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.Format(DiskNumber, Real(ctx), FileSystem, Label, Quick);
        public override string Encode() => $"{Head("F")}|{FileSystem}|{OpCodec.Enc(Label)}|{(Quick ? "1" : "0")}";
    }

    public sealed class ResizeOp : PendingOp
    {
        public long NewSize { get; }
        public long OldSize { get; }

        public ResizeOp(int disk, long offset, string target, long oldSize, long newSize) : base(disk, offset, target)
        {
            OldSize = oldSize; NewSize = newSize;
        }

        public override string Description => (NewSize < OldSize ? "Shrink " : "Extend ") + $"{Target} from {Fmt.Size(OldSize)} to {Fmt.Size(NewSize)}";

        public override void Apply(DiskInfo disk)
        {
            var s = Find(disk);
            var next = disk.Segments.Where(x => !x.IsFree && x.Offset > s.Offset).OrderBy(x => x.Offset).FirstOrDefault();
            long limit = next?.Offset ?? disk.Size - Fmt.MB;
            if (s.Offset + NewSize > limit) throw new InvalidOperationException("There isn't enough unallocated space after this partition.");
            if (s.VolumeSize.HasValue && s.FreeBytes.HasValue)
            {
                long used = s.VolumeSize.Value - s.FreeBytes.Value;
                s.VolumeSize = NewSize;
                s.FreeBytes = Math.Max(0, NewSize - used);
            }
            s.Size = NewSize;
            Note(s, NewSize < OldSize ? "shrink" : "extend");
            disk.Normalize();
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.Resize(DiskNumber, Real(ctx), NewSize);
        public override string Encode() => $"{Head("R")}|{OpCodec.N(OldSize)}|{OpCodec.N(NewSize)}";
    }

    public sealed class CreateOp : PendingOp
    {
        public long Size { get; }
        public char? Letter { get; }
        public string FileSystem { get; }   // null = leave unformatted
        public string Label { get; }

        public CreateOp(int disk, long offset, long size, char? letter, string fs, string label)
            : base(disk, offset, $"disk {disk}")
        {
            Size = size; Letter = letter; FileSystem = fs; Label = label;
        }

        public override string Description
        {
            get
            {
                var parts = new List<string> { $"Create a {Fmt.Size(Size)} partition on disk {DiskNumber}" };
                if (FileSystem != null) parts.Add($"formatted {FileSystem}" + (string.IsNullOrEmpty(Label) ? "" : $" \"{Label}\""));
                if (Letter.HasValue) parts.Add($"as {Letter}:");
                return string.Join(", ", parts);
            }
        }

        public override void Apply(DiskInfo disk)
        {
            if (disk.Style == "RAW") throw new InvalidOperationException("Initialize the disk first.");
            var free = disk.Segments.FirstOrDefault(s => s.IsFree && s.Offset <= Offset && Offset + Size <= s.End);
            if (free == null) throw new InvalidOperationException("That space is no longer unallocated.");
            disk.Segments.Add(new Segment
            {
                Kind = SegmentKind.Data,
                DiskNumber = disk.Number,
                Offset = Offset,
                Size = Size,
                Letter = Letter,
                Label = Label ?? "",
                FileSystem = FileSystem ?? "RAW",
                TypeName = disk.Style == "GPT" ? "Basic data" : "Primary",
                IsPendingNew = true,
                PendingNote = "new",
            });
            disk.Normalize();
        }

        public override void Execute(StorageService svc, ExecContext ctx)
        {
            long actual = svc.CreatePartition(DiskNumber, Offset, Size);
            ctx.Moved(DiskNumber, Offset, actual);
            // Format first: it waits for Windows to bring the new volume up, which the letter needs.
            if (FileSystem != null) svc.Format(DiskNumber, actual, FileSystem, Label, true);
            if (Letter.HasValue) svc.SetLetter(DiskNumber, actual, Letter);
        }

        public override string Encode() =>
            $"{Head("C")}|{OpCodec.N(Size)}|{OpCodec.Ch(Letter)}|{FileSystem ?? "-"}|{OpCodec.Enc(Label)}";
    }

    public sealed class DeleteOp : PendingOp
    {
        public DeleteOp(int disk, long offset, string target) : base(disk, offset, target) { }

        public override string Description => $"Delete {Target}";
        public override bool Destructive => true;

        public override void Apply(DiskInfo disk)
        {
            var s = Find(disk);
            disk.Segments.Remove(s);
            disk.Normalize();
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.Delete(DiskNumber, Real(ctx));
        public override string Encode() => Head("D");
    }

    public sealed class InitializeOp : PendingOp
    {
        public string Style { get; }
        public InitializeOp(int disk, string style) : base(disk, 0, $"disk {disk}") { Style = style; }

        public override string Description => $"Initialize disk {DiskNumber} as {Style}";

        public override void Apply(DiskInfo disk)
        {
            if (disk.Style != "RAW") throw new InvalidOperationException("This disk is already initialized.");
            disk.Style = Style;
            disk.Segments.Clear();
            if (Style == "GPT" && disk.Size >= 16 * Fmt.GB)
            {
                // Windows creates a 16 MB Microsoft Reserved partition when it initializes a GPT disk.
                disk.Segments.Add(new Segment
                {
                    Kind = SegmentKind.Reserved, DiskNumber = disk.Number, Offset = Fmt.MB, Size = 16 * Fmt.MB,
                    TypeName = "MSR (Reserved)", IsHidden = true, IsPendingNew = true, PendingNote = "new",
                });
            }
            disk.Normalize();
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.Initialize(DiskNumber, Style);
        public override string Encode() => $"{Head("I")}|{Style}";
    }

    /// <summary>Removes every partition and leaves the disk uninitialized.</summary>
    public sealed class CleanOp : PendingOp
    {
        public CleanOp(int disk, string target) : base(disk, 0, target) { }

        public override string Description => $"Clean {Target}: remove every partition";
        public override bool Destructive => true;

        public override void Apply(DiskInfo disk)
        {
            if (disk.IsBoot || disk.IsSystem) throw new InvalidOperationException("The Windows disk can't be cleaned.");
            disk.Style = "RAW";
            disk.Segments.Clear();
            disk.LockReason = null;   // a cleaned dynamic or unreadable disk is an ordinary blank disk
            disk.Normalize();
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.Clean(DiskNumber);
        public override string Encode() => Head("X");
    }

    /// <summary>Switches an empty disk between MBR and GPT.</summary>
    public sealed class ConvertOp : PendingOp
    {
        public string Style { get; }
        public ConvertOp(int disk, string target, string style) : base(disk, 0, target) { Style = style; }

        public override string Description => $"Convert {Target} to {Style}";

        public override void Apply(DiskInfo disk)
        {
            if (disk.IsBoot || disk.IsSystem) throw new InvalidOperationException("The Windows disk can't be converted.");
            if (disk.Style == "RAW") throw new InvalidOperationException("Initialize the disk instead - it has no partition style yet.");
            if (disk.Style == Style) throw new InvalidOperationException($"The disk is already {Style}.");
            if (disk.Segments.Any(s => !s.IsFree && s.Kind != SegmentKind.Reserved))
                throw new InvalidOperationException("Only empty disks can be converted. Delete the partitions first.");
            if (Style == "MBR" && disk.Size > 2L * Fmt.TB)
                throw new InvalidOperationException("MBR can only use the first 2 TB of a disk. Keep this disk as GPT.");
            disk.Style = Style;
            disk.Segments.Clear();
            if (Style == "GPT" && disk.Size >= 16 * Fmt.GB)
            {
                disk.Segments.Add(new Segment
                {
                    Kind = SegmentKind.Reserved, DiskNumber = disk.Number, Offset = Fmt.MB, Size = 16 * Fmt.MB,
                    TypeName = "MSR (Reserved)", IsHidden = true, IsPendingNew = true, PendingNote = "new",
                });
            }
            disk.Normalize();
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.ConvertStyle(DiskNumber, Style);
        public override string Encode() => $"{Head("V")}|{Style}";
    }

    /// <summary>Read-only error scan. Not queued: runs straight away.</summary>
    public sealed class CheckOp : PendingOp
    {
        public CheckOp(int disk, long offset, string target) : base(disk, offset, target) { }
        public override string Description => $"Check {Target} for errors";
        public override void Apply(DiskInfo disk) { }
        public override void Execute(StorageService svc, ExecContext ctx) => ctx.Messages.Add(svc.CheckVolume(DiskNumber, Real(ctx)));
        public override string Encode() => Head("K");
    }

    /// <summary>TRIM or defragment. Not queued: runs straight away.</summary>
    public sealed class OptimizeOp : PendingOp
    {
        public OptimizeOp(int disk, long offset, string target) : base(disk, offset, target) { }
        public override string Description => $"Optimize {Target}";
        public override void Apply(DiskInfo disk) { }
        public override void Execute(StorageService svc, ExecContext ctx) => ctx.Messages.Add(svc.OptimizeVolume(DiskNumber, Real(ctx)));
        public override string Encode() => Head("Z");
    }

    /// <summary>Online/offline. Not queued: it runs straight away, but through the same elevated path.</summary>
    public sealed class OnlineOp : PendingOp
    {
        public bool Online { get; }
        public OnlineOp(int disk, bool online) : base(disk, 0, $"disk {disk}") { Online = online; }

        public override string Description => Online ? $"Bring disk {DiskNumber} online" : $"Take disk {DiskNumber} offline";
        public override void Apply(DiskInfo disk) => disk.IsOffline = !Online;
        public override void Execute(StorageService svc, ExecContext ctx) => svc.SetOnline(DiskNumber, Online);
        public override string Encode() => $"{Head("O")}|{(Online ? "1" : "0")}";
    }
}
