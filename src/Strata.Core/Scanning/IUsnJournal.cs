using Strata.Core.Model;

namespace Strata.Core.Scanning;

/// <summary>Where a volume's change journal currently sits.</summary>
public readonly record struct UsnJournalState(ulong JournalId, long FirstUsn, long NextUsn)
{
    /// <summary>
    /// How many bytes of records the journal retains before it trims the oldest.
    /// </summary>
    /// <remarks>
    /// The number that decides whether a volume can go offline for an hour or for a day without
    /// forcing a baseline, and the one that was wrong on this machine: every volume sat at the
    /// Windows default of 32 MB, which C: wrapped through inside a single 15-minute tick under
    /// build load. Zero when the state came from a source that does not report it.
    /// </remarks>
    public ulong MaximumSize { get; init; }

    /// <summary>
    /// Whether a stored cursor can still be resumed from.
    /// </summary>
    /// <remarks>
    /// Two ways it cannot: the journal was deleted and recreated, giving it a new ID, or the journal
    /// wrapped and trimmed away records we had not read yet. Both mean the incremental history has a
    /// hole in it, and a hole is worse than a delay - the only honest recovery is a full baseline.
    /// </remarks>
    public bool CanResumeFrom(UsnCursor cursor)
        => cursor.JournalId == JournalId && cursor.NextUsn >= FirstUsn && cursor.NextUsn <= NextUsn;

    /// <summary>
    /// Where incremental scanning picks up after a baseline: at the journal's position from
    /// <em>before</em> the scan read its first directory.
    /// </summary>
    /// <remarks>
    /// Picking up at the end of the journal instead left everything between the scan passing a
    /// directory and the first tick, some fifteen minutes later, read by neither. On E: that lost
    /// 17 to 50 GB of deletions at a time, which then read as drift and asked for another baseline.
    /// <para>
    /// Reading records the scan has already seen the effect of is harmless: a tick compares what is
    /// recorded with what is on disk now, and finds no difference.
    /// </para>
    /// <para>
    /// None when there is no such position, or when the journal wrapped past it while the scan ran.
    /// Starting fresh is then all that is left.
    /// </para>
    /// </remarks>
    public static UsnCursor ResumeAfterBaseline(UsnJournalState? before, UsnJournalState? after)
    {
        if (before is not { } opening || after is not { } closing)
        {
            return UsnCursor.None;
        }

        var cursor = new UsnCursor(opening.JournalId, opening.NextUsn);

        return closing.CanResumeFrom(cursor) ? cursor : UsnCursor.None;
    }
}

/// <summary>A persisted position in a volume's change journal.</summary>
public readonly record struct UsnCursor(ulong JournalId, long NextUsn)
{
    public static readonly UsnCursor None = new(0, 0);

    /// <summary>
    /// A position no journal can be resumed from, which makes a tick ask for a baseline.
    /// </summary>
    /// <remarks>
    /// Real journal IDs are creation timestamps, so 1 is never one. Different from
    /// <see cref="None"/>, which means "start from wherever the journal is now".
    /// </remarks>
    public static readonly UsnCursor Unresumable = new(1, 0);

    public bool IsSet => JournalId != 0;
}

/// <summary>One batch of journal records plus the position to resume from.</summary>
public sealed class UsnReadResult
{
    public required UsnReadStatus Status { get; init; }

    public IReadOnlyList<UsnChange> Changes { get; init; } = [];

    /// <summary>Where the next read should start. Only meaningful when <see cref="Status"/> is Ok.</summary>
    public long NextUsn { get; init; }

    /// <summary>
    /// The journal this was read from.
    /// </summary>
    /// <remarks>
    /// Carried out rather than assumed from the request, because the very first read has no cursor
    /// and therefore no journal ID to echo back. Persisting a zero here produces a cursor that never
    /// registers as set, so every tick silently restarts from the head and no change is ever seen.
    /// </remarks>
    public ulong JournalId { get; init; }

    /// <summary>True when the journal held more records than this read was allowed to return.</summary>
    public bool MoreAvailable { get; init; }

    public int NativeErrorCode { get; init; }
}

/// <summary>
/// Reads a volume's NTFS change journal.
/// </summary>
/// <remarks>
/// The seam that keeps the incremental scanner testable. Everything interesting about Tier 2 -
/// coalescing records, resolving paths, handling renames as moves, deciding when the journal has
/// gone stale - can be exercised against a scripted list of changes with no filesystem involved.
/// </remarks>
public interface IUsnJournal
{
    /// <summary>Reads the journal's current bounds, or null if it cannot be queried.</summary>
    UsnJournalState? TryGetState();

    /// <summary>
    /// Reads changes from <paramref name="cursor"/> onward.
    /// </summary>
    /// <param name="maxRecords">
    /// Ceiling on records returned in one call. Blocking until a 500k-record backlog drains is what
    /// would cause the stall the whole design exists to avoid, so a read takes a bounded bite and
    /// resumes next tick.
    /// <para>
    /// Stopping early is safe only while the cursor stays inside the journal's window, which is a
    /// circular buffer of 32 MiB on this machine's C:. A caller that stops early must come back
    /// promptly — see <see cref="UsnReadResult.MoreAvailable"/> — or it will be trimmed past and
    /// have nothing to resume from.
    /// </para>
    /// </param>
    UsnReadResult Read(UsnCursor cursor, int maxRecords);
}

/// <summary>Reads the current size of files the journal says have changed.</summary>
/// <remarks>
/// Separate from <see cref="IUsnJournal"/> because it is a different mechanism answering a different
/// question. The journal says *which* files moved; this says *how big they are now*. Splitting them
/// keeps each testable on its own.
/// </remarks>
public interface IFileMetadataReader
{
    /// <summary>
    /// Reads current metadata for a file, by ID, relative to a volume.
    /// </summary>
    /// <param name="metadata">Only meaningful when the result is <see cref="FileReadStatus.Ok"/>.</param>
    FileReadStatus ReadById(long fileId, out FileMetadata metadata);
}

/// <summary>What asking about a file by its ID came to.</summary>
public enum FileReadStatus
{
    Ok = 0,

    /// <summary>No file has this ID any more. Routine: it was deleted after the journal named it.</summary>
    Gone,

    /// <summary>
    /// The file is there and would not be opened: held exclusively, or not ours to read.
    /// </summary>
    /// <remarks>
    /// Not the same as gone, and it was taken for it. A baseline reads sizes from the directory and
    /// opens no file, so it records <c>pagefile.sys</c>; the first tick to see it change could not
    /// open it and took it off the totals, 12 GiB on E: and 2 on C:, until the next baseline.
    /// </remarks>
    Unreadable,
}

/// <summary>Current metadata for one file.</summary>
public readonly record struct FileMetadata(
    long LogicalSize,
    long SizeOnDisk,
    uint RawAttributes,
    DateTime LastWriteUtc,
    int LinkCount)
{
    /// <summary>
    /// True when several directory entries point at this file, so a size change has to be applied
    /// to more than one row and only one of them may count toward rollups.
    /// </summary>
    public bool HasMultipleLinks => LinkCount > 1;
}
