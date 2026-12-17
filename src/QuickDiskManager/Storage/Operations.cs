using System;
using System.Collections.Generic;
using System.Linq;

namespace QuickDiskManager.Storage
{
    /// <summary>Carries state between operations while a queue is being applied.</summary>
    public sealed class ExecContext
    {
        // A new partition may land at a slightly different offset than requested;
        // later operations that target it are redirected here.
        readonly Dictionary<string, long> _moved = new Dictionary<string, long>();

        public long Resolve(int disk, long offset) =>
            _moved.TryGetValue(disk + ":" + offset, out var actual) ? actual : offset;

        public void Moved(int disk, long requested, long actual)
        {
            if (requested != actual) _moved[disk + ":" + requested] = actual;
        }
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
            if (Letter.HasValue) svc.SetLetter(DiskNumber, actual, Letter);
            if (FileSystem != null) svc.Format(DiskNumber, actual, FileSystem, Label, true);
        }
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
            disk.Normalize();
        }

        public override void Execute(StorageService svc, ExecContext ctx) => svc.Initialize(DiskNumber, Style);
    }
}
