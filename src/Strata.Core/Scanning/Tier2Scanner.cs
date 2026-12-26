using Strata.Core.Diffing;
using Strata.Core.Model;

namespace Strata.Core.Scanning;

/// <summary>Tunables for an incremental tick.</summary>
public sealed record Tier2Options
{
    /// <summary>
    /// Ceiling on journal records taken in one read of the journal.
    /// </summary>
    /// <remarks>
    /// The brief sets a hard budget of two seconds for the common case but does not say what happens
    /// when a game install or a component-store servicing produces several hundred thousand records
    /// at once. Draining that synchronously is exactly the stall the whole design exists to avoid,
    /// so a tick takes a bounded bite, and another only while <see cref="MayReadAgain"/> says there
    /// is time left in its budget. Whatever is left after that waits for the next tick.
    /// <para>
    /// Falling behind is safe only for as long as the journal still holds the cursor's position. It
    /// is a fixed-size circular buffer — 32 MiB on this machine's C: — and once it wraps past us
    /// there is nothing left to resume from. <see cref="Tier2Result.CatchingUp"/> is therefore a
    /// signal the caller has to act on, not a statistic.
    /// </para>
    /// </remarks>
    public int MaxRecordsPerTick { get; init; } = 50_000;

    /// <summary>
    /// How long a tick should take. Decides whether to read again; a single read that exceeds it is
    /// logged, not cut short.
    /// </summary>
    public TimeSpan Budget { get; init; } = TimeSpan.FromSeconds(2);

    /// <summary>
    /// Whether a tick that left records behind has time to go back for more.
    /// </summary>
    /// <remarks>
    /// A tick used to stop at one read however quick it was. On E: a read of 50,000 records takes
    /// about 0.3 s, so a tick a minute spent 0.5% of its time draining a journal that was 424 MB
    /// behind in 512 MB, and the volume came within minutes of losing its place.
    /// <para>
    /// Twice the last read has to fit: once for the next read, and once for recording what the tick
    /// found, which happens after the last of them.
    /// </para>
    /// </remarks>
    public bool MayReadAgain(bool catchingUp, TimeSpan elapsed, TimeSpan lastRead)
        => catchingUp && elapsed + (2 * lastRead) <= Budget;
}

/// <summary>What one incremental tick did.</summary>
public sealed class Tier2Result
{
    public required UsnReadStatus Status { get; init; }

    /// <summary>Cursor to persist. Only meaningful when <see cref="Status"/> is Ok.</summary>
    public UsnCursor Cursor { get; init; }

    /// <summary>Per-directory own-deltas, ready for the diff engine.</summary>
    public IReadOnlyDictionary<long, DirectoryDelta> Deltas { get; init; }
        = new Dictionary<long, DirectoryDelta>();

    public int RecordsRead { get; init; }

    public int EntriesTouched { get; init; }

    public int MetadataReads { get; init; }

    /// <summary>
    /// True when the journal held more than this tick was allowed to take.
    /// </summary>
    /// <remarks>
    /// A volume in this state is losing a race, not merely reporting a backlog: it is generating
    /// records faster than one capped tick per interval can drain, and the journal it is falling
    /// behind in is finite. The scheduler shortens the interval until this goes false.
    /// </remarks>
    public bool CatchingUp { get; init; }

    public TimeSpan Duration { get; init; }

    public TimeSpan JournalReadDuration { get; init; }

    public TimeSpan ApplyDuration { get; init; }

    public TimeSpan MetadataDuration { get; init; }

    public TimeSpan StoreDuration { get; init; }

    public int DirectoryChanges { get; init; }

    /// <summary>Directories this tick re-parented or renamed, already applied to the store.</summary>
    public IReadOnlyList<long> MovedDirectories { get; init; } = [];

    /// <summary>
    /// Recorded directories this tick saw deleted.
    /// </summary>
    /// <remarks>
    /// Not applied by the scanner. The caller removes them once <see cref="Deltas"/> have been
    /// applied, because the deletions of the files they held are among those deltas and need the
    /// directory still in place to reach its ancestors.
    /// </remarks>
    public IReadOnlyList<long> RemovedDirectories { get; init; } = [];

    /// <summary>A baseline is the only way forward, because the journal cannot bridge the gap.</summary>
    public bool RequiresBaseline => Status is UsnReadStatus.JournalInvalidated or UsnReadStatus.JournalNotActive;

    /// <summary>
    /// What kind of remedy this tick needs, for a scheduler deciding whether to force the issue.
    /// </summary>
    /// <remarks>
    /// Narrower than <see cref="RequiresBaseline"/>, which covers a volume with no journal at all.
    /// A baseline would refresh that volume's totals and change nothing about its ability to tick:
    /// only an elevated <c>strata enable-journal</c> does that, and running a three-minute scan
    /// every six hours to not fix it would be worse than saying so.
    /// </remarks>
    public DeferralKind Deferral => Status switch
    {
        UsnReadStatus.Ok => DeferralKind.None,
        UsnReadStatus.JournalInvalidated => DeferralKind.NeedsBaseline,
        _ => DeferralKind.NeedsPerson,
    };
}

/// <summary>
/// Brings a volume's recorded state up to date from the NTFS change journal.
/// </summary>
/// <remarks>
/// The strategy that makes the product viable. A full walk costs time proportional to what exists;
/// this costs time proportional to what changed, which on a quiet fifteen minutes is nearly nothing.
/// <para>
/// The journal never carries file sizes, so the sequence is: read records, reduce to the distinct
/// set of affected files, and read metadata for only those. Reading the journal answers the
/// expensive question - *which* files to look at - that a full walk spends all its time
/// rediscovering.
/// </para>
/// <para>
/// Pure orchestration: the journal, the metadata reads and the store are all injected, so renames,
/// deletions and hardlink fan-out are testable against in-memory fakes.
/// </para>
/// </remarks>
public sealed class Tier2Scanner
{
    private readonly IUsnJournal _journal;
    private readonly IFileMetadataReader _metadata;
    private readonly Tier2Options _options;
    private readonly System.Diagnostics.Stopwatch _metaClock = new();
    private readonly System.Diagnostics.Stopwatch _storeClock = new();
    private int _dirChanges;
    private List<long> _movedDirectories = [];
    private List<long> _removedDirectories = [];

    /// <summary>Parents already found in the store this run, so each is looked up once.</summary>
    private readonly HashSet<long> _recordedParents = [];

    public Tier2Scanner(IUsnJournal journal, IFileMetadataReader metadata, Tier2Options? options = null)
    {
        ArgumentNullException.ThrowIfNull(journal);
        ArgumentNullException.ThrowIfNull(metadata);

        _journal = journal;
        _metadata = metadata;
        _options = options ?? new Tier2Options();
    }

    public Tier2Result Run(UsnCursor cursor, IFileStateStore store)
    {
        ArgumentNullException.ThrowIfNull(store);

        var clock = System.Diagnostics.Stopwatch.StartNew();
        var readClock = System.Diagnostics.Stopwatch.StartNew();
        var read = _journal.Read(cursor, _options.MaxRecordsPerTick);
        readClock.Stop();

        if (read.Status != UsnReadStatus.Ok)
        {
            return new Tier2Result { Status = read.Status, Duration = clock.Elapsed };
        }

        var deltas = new Dictionary<long, DirectoryDelta>();
        var metadataReads = 0;
        var touched = 0;
        _metaClock.Reset();
        _storeClock.Reset();
        _dirChanges = 0;
        _movedDirectories = [];
        _removedDirectories = [];
        _recordedParents.Clear();

        // Coalesce first. A single file written in a loop produces hundreds of DATA_EXTEND records,
        // and reading its size once at the end is both cheaper and more correct than reading it
        // repeatedly and recording sizes that were true only momentarily.
        var applyClock = System.Diagnostics.Stopwatch.StartNew();

        foreach (var target in Coalesce(read.Changes))
        {
            touched += Apply(target, store, deltas, ref metadataReads);
        }

        applyClock.Stop();
        clock.Stop();

        return new Tier2Result
        {
            Status = UsnReadStatus.Ok,
            Cursor = new UsnCursor(read.JournalId, read.NextUsn),
            Deltas = deltas,
            RecordsRead = read.Changes.Count,
            EntriesTouched = touched,
            MetadataReads = metadataReads,
            CatchingUp = read.MoreAvailable,
            Duration = clock.Elapsed,
            JournalReadDuration = readClock.Elapsed,
            ApplyDuration = applyClock.Elapsed,
            MetadataDuration = _metaClock.Elapsed,
            StoreDuration = _storeClock.Elapsed,
            DirectoryChanges = _dirChanges,
            MovedDirectories = _movedDirectories,
            RemovedDirectories = _removedDirectories,
        };
    }

    /// <summary>
    /// Reduces a tick's records to one entry per affected file, keeping the union of what happened.
    /// </summary>
    private static List<CoalescedChange> Coalesce(IReadOnlyList<UsnChange> changes)
    {
        var byFile = new Dictionary<long, CoalescedChange>();

        foreach (var change in changes)
        {
            if (byFile.TryGetValue(change.FileId, out var existing))
            {
                byFile[change.FileId] = existing.Merge(change);
            }
            else
            {
                byFile[change.FileId] = CoalescedChange.From(change);
            }
        }

        return [.. byFile.Values];
    }

    /// <summary>Applies one file's coalesced change to the store, accumulating directory deltas.</summary>
    private int Apply(
        CoalescedChange change,
        IFileStateStore store,
        Dictionary<long, DirectoryDelta> deltas,
        ref int metadataReads)
    {
        if (change.IsDirectory)
        {
            _dirChanges++;
            ApplyDirectory(change, store, deltas);
            return 0;
        }

        _storeClock.Start();
        var known = store.GetEntriesByFileId(change.FileId);
        _storeClock.Stop();

        _metaClock.Start();
        var read = _metadata.ReadById(change.FileId, out var current);
        _metaClock.Stop();
        metadataReads++;

        if (read == FileReadStatus.Unreadable && (change.Kind & UsnChangeKind.Deleted) == 0)
        {
            // Still there, at a size only its directory could tell us. The recorded one stands until
            // a baseline reads it. With a deletion in the journal it is on its way out instead: a
            // file being deleted refuses to open too.
            return 0;
        }

        if (read != FileReadStatus.Ok)
        {
            // Gone. Its last recorded size is the correct final value: the journal cannot tell us
            // how big it was, and the filesystem no longer can either.
            return RemoveAll(known, store, deltas);
        }

        // The journal names the directory a record was about, which is not always where the file is.
        // Installers create a file in a staging directory, link it into place and delete the staging
        // link; read as one change, the last record names the directory that is already gone. 24,342
        // files on C: were recorded that way, 5.3 GB that no total included. So where links are
        // involved, or the directory named is not one we know, ask the filesystem.
        var parentRecorded = IsRecorded(change.ParentId, store);

        if (!parentRecorded || MayHaveLeftParent(change.Kind, current))
        {
            if (TryLocate(change.FileId, store, out var parentId, out var actualName))
            {
                change = change with
                {
                    ParentId = parentId,
                    Name = actualName,
                    Kind = change.Kind & ~UsnChangeKind.HardLinkChanged,
                };
            }
            else if (!parentRecorded)
            {
                // Somewhere the tree does not reach: excluded from the scan, or not readable. A row
                // there would be in no directory's total, so none is written, and what was recorded
                // where the file used to be goes.
                return current.HasMultipleLinks ? 0 : RemoveAll(known, store, deltas);
            }
        }

        var name = ResolveName(change, known);

        if (name.Length == 0)
        {
            // Neither the journal nor the filesystem would give us a name, and we have no record of
            // this file. Nothing can be attributed to a path we cannot name, so skip rather than
            // invent one.
            return 0;
        }

        // A hardlink change names the link that was added or removed, not where the file lives now.
        // Read as a location, the removal of a link was treated as a move to it: the surviving link
        // was retired as stale and the file recorded again where it no longer is. The link count
        // says which it was. Fewer links than recorded means one went, and it is the one named here;
        // if it is not among the links recorded, it was never counted or has already been retired.
        if (IsLinkChangeOnly(change.Kind) && current.LinkCount <= known.Count)
        {
            var removed = change.Name.Length > 0
                ? FindAt(known, change.ParentId, change.Name)
                : FindAtParent(known, change.ParentId);

            return removed is { } link ? Retire(link, store, deltas) : 0;
        }

        var touched = 0;

        // Split what we already know about this file into the entry at its current location and
        // everything recorded elsewhere.
        StoredEntry? previous = null;
        var elsewhere = new List<StoredEntry>();

        foreach (var entry in known)
        {
            if (entry.ParentId == change.ParentId && string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                previous = entry;
            }
            else
            {
                elsewhere.Add(entry);
            }
        }

        // What "elsewhere" means depends on how many links the file actually has. With one link, any
        // other recorded location is a leftover from a rename or a move, and dropping it here is
        // what makes a move behave as a move rather than as a create plus an orphan. With several
        // links, those other locations are real hardlinks and must be left alone.
        if (!current.HasMultipleLinks)
        {
            foreach (var stale in elsewhere)
            {
                Accumulate(deltas, stale.ParentId, stale.Removal);
                store.Delete(stale.ParentId, stale.Name);
                touched++;
            }

            elsewhere.Clear();
        }

        // A rename that changes only the case of a name finds its own entry above, because NTFS
        // names compare without case, but the stored key is still the old spelling. Writing the new
        // one beside it would record the file twice, and its deletion would then subtract it twice.
        if (previous is { } own && !string.Equals(own.Name, name, StringComparison.Ordinal))
        {
            store.Delete(own.ParentId, own.Name);
        }

        // Anything else recorded under this name is no longer there: a directory holds one entry
        // per name. This is the replace-by-rename that atomic saves, extractors and updaters all use
        // - write a temporary, rename it over the original - and the replacement's records arrive
        // before the original's deletion. Overwriting the original's row instead of retiring it left
        // that deletion with nothing to find, so the original's bytes stayed in the totals for good:
        // 478 GB on E: in six weeks of a pipeline that unpacks and repacks games.
        if (previous is null
            && store.TryGetEntry(change.ParentId, name, out var occupant)
            && occupant.FileId != change.FileId)
        {
            touched += Retire(occupant, store, deltas);
        }

        // Exactly one entry per file owns its bytes; further links count zero, so directory rollups
        // sum to the volume total rather than counting shared extents once per link. Ownership is
        // decided against entries that survive this tick, not against ones just removed as stale -
        // getting that wrong made a renamed file look like a hardlink to its own former self. A file
        // with one link owns its bytes there whatever was recorded before: the entry that owned them
        // may be one just removed as stale, which is how a baseline that caught a file mid-move, and
        // so recorded it twice, would have lost it.
        var ownsBytes = !current.HasMultipleLinks
            || (previous is not null
                ? !previous.Value.IsHardLink
                : !elsewhere.Any(static e => !e.IsHardLink));

        var updated = new StoredEntry(
            change.ParentId,
            name,
            change.FileId,
            current.LogicalSize,
            current.SizeOnDisk,
            IsHardLink: !ownsBytes);

        var before = previous?.CountedBytes ?? 0;
        var after = updated.CountedBytes;

        store.Upsert(updated);
        touched++;

        Accumulate(deltas, change.ParentId, new DirectoryDelta(
            after - before,
            Math.Abs(after - before),
            previous is null ? 1 : 0,
            0,
            updated.CountedOnDisk - (previous?.CountedOnDisk ?? 0)));

        return touched;
    }

    /// <summary>
    /// Applies a change to a directory entry: one appearing, moving, being renamed, or going.
    /// </summary>
    /// <remarks>
    /// Directories carry no bytes of their own; their totals come from the files beneath them. What
    /// a directory record changes is the shape of the tree those totals travel up, and until this
    /// was handled only a new directory changed it. A moved directory kept its old parent, so
    /// everything later written beneath it was credited to the folder it had left; a deleted one
    /// stayed in the tree for good, as an empty folder the Explorer still listed.
    /// </remarks>
    private void ApplyDirectory(CoalescedChange change, IFileStateStore store, Dictionary<long, DirectoryDelta> deltas)
    {
        _storeClock.Start();
        var seen = store.TryGetDirectory(change.FileId, out var recorded);
        _storeClock.Stop();

        if ((change.Kind & UsnChangeKind.Deleted) != 0)
        {
            // Taken out of the tree only after this tick's deltas are applied: the files it held
            // were deleted first, in this tick, and their deletions still have to travel up through
            // it. A directory created and deleted inside the tick was never recorded at all.
            if (seen)
            {
                _removedDirectories.Add(change.FileId);
            }

            return;
        }

        if (!seen)
        {
            // A new directory has to be recorded so its children have somewhere to attach.
            if (TryResolveName(change, out var dirName))
            {
                _storeClock.Start();
                store.AddDirectory(change.FileId, change.ParentId, dirName);
                _storeClock.Stop();

                Accumulate(deltas, change.ParentId, new DirectoryDelta(0, 0, 0, 0, DirCountDelta: 1));
            }

            return;
        }

        // Only a rename can move a directory or change its name, and resolving a name costs a call
        // per directory under the unprivileged read, so nothing else is looked at.
        if ((change.Kind & (UsnChangeKind.RenamedFrom | UsnChangeKind.RenamedTo)) == 0)
        {
            return;
        }

        var name = TryResolveName(change, out var resolved) ? resolved : recorded.Name;

        if (recorded.ParentId == change.ParentId && string.Equals(recorded.Name, name, StringComparison.Ordinal))
        {
            return;
        }

        if (recorded.ParentId != change.ParentId)
        {
            // Its totals are what was recorded before this tick, which is what the old chain holds;
            // anything this tick adds beneath it travels up the new chain on its own.
            Accumulate(deltas, recorded.ParentId, recorded.Departure);
            Accumulate(deltas, change.ParentId, recorded.Arrival);
        }

        _storeClock.Start();
        store.MoveDirectory(change.FileId, change.ParentId, name);
        _storeClock.Stop();

        _movedDirectories.Add(change.FileId);
    }

    /// <summary>
    /// Drops every entry for a file that no longer exists.
    /// </summary>
    /// <remarks>
    /// Each link is removed separately, but only the byte-owning one moves the directory totals:
    /// the others never contributed bytes, so subtracting them would take the volume below its real
    /// size.
    /// </remarks>
    private static int RemoveAll(
        IReadOnlyList<StoredEntry> known,
        IFileStateStore store,
        Dictionary<long, DirectoryDelta> deltas)
    {
        var removed = 0;

        foreach (var entry in known)
        {
            Accumulate(deltas, entry.ParentId, entry.Removal);
            store.Delete(entry.ParentId, entry.Name);
            removed++;
        }

        return removed;
    }

    /// <summary>
    /// Retires one entry of a file that is otherwise still on disk: its name now belongs to a
    /// different file, or this one link was removed.
    /// </summary>
    /// <remarks>
    /// If the entry owned its file's bytes and the file has other links still recorded, ownership
    /// passes to one of them. Otherwise the bytes would leave the totals while the file is still on
    /// disk under another name.
    /// </remarks>
    private static int Retire(StoredEntry entry, IFileStateStore store, Dictionary<long, DirectoryDelta> deltas)
    {
        Accumulate(deltas, entry.ParentId, entry.Removal);
        store.Delete(entry.ParentId, entry.Name);

        if (entry.IsHardLink)
        {
            return 1;
        }

        var links = store.GetEntriesByFileId(entry.FileId);

        if (links.Count > 0)
        {
            var heir = links[0] with { IsHardLink = false };
            store.Upsert(heir);
            Accumulate(deltas, heir.ParentId, new DirectoryDelta(heir.CountedBytes, 0, 0, 0, heir.CountedOnDisk));
        }

        return 1;
    }

    private bool IsRecorded(long directoryId, IFileStateStore store)
    {
        if (_recordedParents.Contains(directoryId))
        {
            return true;
        }

        _storeClock.Start();
        var recorded = store.DirectoryExists(directoryId);
        _storeClock.Stop();

        // Only a yes is kept. A directory not recorded yet may be recorded later in the same run.
        if (recorded)
        {
            _recordedParents.Add(directoryId);
        }

        return recorded;
    }

    /// <summary>
    /// Whether the directory the last record names may be one the file is no longer in.
    /// </summary>
    /// <remarks>
    /// True once a link was involved, except for a plain link added to or removed from a file that
    /// still has several: there the record names the link that changed, and that is what is wanted.
    /// </remarks>
    private static bool MayHaveLeftParent(UsnChangeKind kind, in FileMetadata current)
        => (kind & UsnChangeKind.HardLinkChanged) != 0
           && (!current.HasMultipleLinks || !IsLinkChangeOnly(kind));

    /// <summary>Finds the recorded directory a file is in now, and its name there.</summary>
    private bool TryLocate(long fileId, IFileStateStore store, out long parentId, out string name)
    {
        parentId = 0;
        name = "";

        if (_metadata is not IFilePathResolver resolver)
        {
            return false;
        }

        _metaClock.Start();
        var resolved = resolver.TryGetPath(fileId, out var path);
        _metaClock.Stop();

        var separator = resolved ? path.LastIndexOf('\\') : -1;

        if (separator < 0 || separator == path.Length - 1)
        {
            return false;
        }

        _storeClock.Start();
        var found = store.TryFindDirectory(path[..separator], out parentId);
        _storeClock.Stop();

        name = path[(separator + 1)..];
        return found;
    }

    private string ResolveName(CoalescedChange change, IReadOnlyList<StoredEntry> known)
    {
        if (change.Name.Length > 0)
        {
            return change.Name;
        }

        // Under the unprivileged journal read the record's name is redacted, so fall back to the
        // path the filesystem reports for this file ID.
        if (TryResolveName(change, out var resolved))
        {
            return resolved;
        }

        var existing = FindAtParent(known, change.ParentId);
        return existing?.Name ?? "";
    }

    private bool TryResolveName(CoalescedChange change, out string name)
    {
        name = "";

        if (change.Name.Length > 0)
        {
            name = change.Name;
            return true;
        }

        if (_metadata is IFilePathResolver resolver && resolver.TryGetPath(change.FileId, out var path))
        {
            var separator = path.LastIndexOf('\\');
            name = separator >= 0 ? path[(separator + 1)..] : path;
            return name.Length > 0;
        }

        return false;
    }

    private static StoredEntry? FindAt(IReadOnlyList<StoredEntry> entries, long parentId, string name)
    {
        foreach (var entry in entries)
        {
            if (entry.ParentId == parentId && string.Equals(entry.Name, name, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }

        return null;
    }

    private static StoredEntry? FindAtParent(IReadOnlyList<StoredEntry> entries, long parentId)
    {
        foreach (var entry in entries)
        {
            if (entry.ParentId == parentId)
            {
                return entry;
            }
        }

        return null;
    }

    /// <summary>A link was added or removed, and nothing arrived, left or was renamed.</summary>
    private static bool IsLinkChangeOnly(UsnChangeKind kind)
        => (kind & UsnChangeKind.HardLinkChanged) != 0
           && (kind & (UsnChangeKind.Created | UsnChangeKind.RenamedFrom | UsnChangeKind.RenamedTo)) == 0;

    private static void Accumulate(Dictionary<long, DirectoryDelta> deltas, long directoryId, DirectoryDelta delta)
        => deltas[directoryId] = deltas.TryGetValue(directoryId, out var existing) ? existing + delta : delta;

    /// <summary>All of a tick's records for one file, merged.</summary>
    private readonly record struct CoalescedChange(
        long FileId,
        long ParentId,
        string Name,
        UsnChangeKind Kind,
        bool IsDirectory)
    {
        internal static CoalescedChange From(UsnChange change)
            => new(change.FileId, change.ParentId, change.Name, change.Kind, change.IsDirectory);

        /// <summary>
        /// Later records win for location, because the last one is where the file ended up. That is
        /// what turns a rename pair into a single move rather than a delete plus a create.
        /// </summary>
        internal CoalescedChange Merge(UsnChange change)
            => new(
                FileId,
                change.ParentId,
                change.Name.Length > 0 ? change.Name : Name,
                Kind | change.Kind,
                IsDirectory || change.IsDirectory);
    }
}

/// <summary>Resolves a file's path from its ID, for when the journal redacts names.</summary>
public interface IFilePathResolver
{
    bool TryGetPath(long fileId, out string volumeRelativePath);
}
