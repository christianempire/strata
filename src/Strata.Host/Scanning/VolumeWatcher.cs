using System.Diagnostics;
using Microsoft.Data.Sqlite;
using Strata.Core.Diffing;
using Strata.Core.Model;
using Strata.Core.Rollup;
using Strata.Core.Scanning;
using Strata.Platform;
using Strata.Storage;

namespace Strata.Host.Scanning;

/// <summary>What one incremental tick did, in the terms a caller wants to report.</summary>
/// <remarks>
/// A returned value rather than a written line, because there are now two callers with different
/// output: the <c>watch</c> verb prints it to a console, and the hosted scheduler logs it. The tick
/// itself has no opinion about either.
/// </remarks>
internal sealed record TickOutcome
{
    internal required ScanTier Tier { get; init; }

    /// <summary>False when the gate deferred, or when there was nothing to do.</summary>
    internal required bool Ran { get; init; }

    /// <summary>Why nothing ran, when nothing did.</summary>
    internal string Deferral { get; init; } = "";

    /// <summary>
    /// What would fix it, when nothing ran.
    /// </summary>
    /// <remarks>
    /// The reason in words is for the log and the screen; this is for the scheduler, which has to
    /// decide between waiting, forcing the tick, and running a baseline. Deriving one from the other
    /// by matching on text is how a message becomes load-bearing.
    /// </remarks>
    internal DeferralKind Kind { get; init; }

    internal int RecordsRead { get; init; }

    /// <summary>How many times the journal was read. More than one only while catching up.</summary>
    internal int JournalReads { get; init; }

    internal int MetadataReads { get; init; }

    internal int DirectoryChanges { get; init; }

    internal bool CatchingUp { get; init; }

    internal TimeSpan Duration { get; init; }

    internal TimeSpan JournalRead { get; init; }

    internal TimeSpan Apply { get; init; }

    internal TimeSpan Metadata { get; init; }

    internal TimeSpan Store { get; init; }

    internal long RollupMs { get; init; }

    /// <summary>
    /// Every directory whose subtree total moved this tick, ancestors included.
    /// </summary>
    /// <remarks>
    /// Carried on the outcome only so <c>--rollup-log</c> can record it. It is the set a sparse
    /// history model would consider writing a row for, and it is computed to do the update anyway.
    /// </remarks>
    internal IReadOnlyDictionary<long, DirectoryDelta> RollupFanOut { get; init; }
        = new Dictionary<long, DirectoryDelta>();

    /// <summary>The subset that changed directly rather than by inheriting a descendant's change.</summary>
    internal IReadOnlyDictionary<long, DirectoryDelta> Seeds { get; init; }
        = new Dictionary<long, DirectoryDelta>();

    /// <summary>Cost of recording this tick's directory history.</summary>
    internal long HistoryMs { get; init; }

    /// <summary>Rows the history recorded. The number the storage model turns on.</summary>
    internal int HistoryRows { get; init; }

    internal long EventMs { get; init; }

    internal long CommitMs { get; init; }

    internal IReadOnlyList<AttributedChange> Changes { get; init; } = [];

    /// <summary>
    /// How far the recorded total has outgrown used space since the last baseline, or null when
    /// there is no baseline to measure from. See <see cref="RollupDrift"/>.
    /// </summary>
    internal long? OvercountBytes { get; init; }

    /// <summary>The tick budget from the brief. An overrun is logged, never silently absorbed.</summary>
    internal bool OverBudget => Duration > TimeSpan.FromSeconds(2);

    internal static TickOutcome Skipped(ScanTier tier, string reason, DeferralKind kind)
        => new() { Tier = tier, Ran = false, Deferral = reason, Kind = kind };
}

/// <summary>
/// Keeps one volume up to date from the change journal.
/// </summary>
/// <remarks>
/// Extracted from the <c>watch</c> verb in Phase 3 so the API host can run the same code rather than
/// a second implementation of it. The behaviour is unchanged: read the journal from the persisted
/// cursor, apply the deltas, record the tick as a snapshot, attribute the change, and commit the
/// cursor in the same transaction as the data it describes.
/// </remarks>
internal sealed class VolumeWatcher : IDisposable
{
    private readonly StrataDatabase _database;
    private readonly IUsnJournal _journal;
    private readonly IFileMetadataReader _metadata;

    /// <summary>
    /// The directory tree, loaded once and kept.
    /// </summary>
    /// <remarks>
    /// Half a million rows on a system volume. Re-reading it every tick would cost more than the
    /// journal read the tick exists to perform, and the tree only changes when a directory is
    /// created or removed — which Tier 2 sees and can apply in place.
    /// </remarks>
    private Dictionary<long, DirectoryNode>? _tree;

    /// <summary>What the last baseline measured, read once: a baseline replaces the watcher.</summary>
    private BaselineMeasurement? _baseline;
    private bool _baselineRead;

    internal VolumeWatcher(VolumeIdentity volume, StrataDatabase database)
        : this(volume, database, new Win32UsnJournal(volume), new Win32FileMetadataReader(volume))
    {
    }

    /// <summary>Takes the journal and the metadata reads, so a tick can be tested without a volume.</summary>
    internal VolumeWatcher(
        VolumeIdentity volume, StrataDatabase database, IUsnJournal journal, IFileMetadataReader metadata)
    {
        Volume = volume;
        _database = database;
        _journal = journal;
        _metadata = metadata;
    }

    /// <summary>
    /// The volume as last enumerated.
    /// </summary>
    /// <remarks>
    /// Settable because the watcher outlives the enumeration that created it, and the free space it
    /// carries is what each tick's snapshot records. Fixed at construction, every snapshot repeated
    /// the free space of the moment the process started: E: logged ten distinct values in a week of
    /// writing and deleting hundreds of gigabytes.
    /// </remarks>
    internal VolumeIdentity Volume { get; set; }

    [System.Diagnostics.CodeAnalysis.SuppressMessage(
        "Performance",
        "CA1859:Use concrete types when possible",
        Justification = "The gate is an abstraction boundary on purpose: it is what lets the " +
                        "scheduler's behaviour be tested without a game running. A virtual call " +
                        "once per volume per fifteen minutes is not a cost worth the coupling.")]
    internal TickOutcome Tick(IScanGate gate, StrataSettings settings, bool ignoreGate = false)
    {
        ArgumentNullException.ThrowIfNull(gate);
        ArgumentNullException.ThrowIfNull(settings);

        using var connection = _database.Open();
        var volumeId = VolumeRepository.Upsert(connection, Volume);

        if (!IncrementalRepository.HasBaseline(connection, volumeId))
        {
            // Not escalated to an automatic baseline: scanning a volume nobody has asked about is
            // the behaviour b81c880 removed on purpose.
            return TickOutcome.Skipped(
                ScanTier.Full, "no baseline yet; run 'strata scan' first", DeferralKind.NeedsPerson);
        }

        if (settings.Paused)
        {
            return TickOutcome.Skipped(ScanTier.Incremental, "paused", DeferralKind.Paused);
        }

        var decision = ignoreGate ? GateDecision.Allow : gate.CanScan(ScanTier.Incremental);

        if (!decision.Allowed)
        {
            return TickOutcome.Skipped(
                ScanTier.Incremental,
                $"deferred: {decision.Reason}{Detail(decision)}",
                KindOf(decision.Reason));
        }

        // Everything from here to the commit reads or writes a disk, on a thread that is ours. Short
        // as it is, it runs four times an hour all day, and background mode was only ever entered by
        // a baseline's workers.
        using var quiet = settings.BackgroundIo ? new BackgroundIoScope() : null;

        var cursor = IncrementalRepository.GetCursor(connection, volumeId);
        var options = new Tier2Options { MaxRecordsPerTick = settings.MaxRecordsPerTick };
        var scanner = new Tier2Scanner(_journal, _metadata, options);

        var clock = Stopwatch.StartNew();

        using var transaction = connection.BeginTransaction();
        using var store = new SqliteFileStateStore(connection, volumeId, transaction);

        var work = new TickWork();
        var rollupMs = 0L;
        var catchingUp = false;
        var readClock = new Stopwatch();

        do
        {
            readClock.Restart();

            var result = scanner.Run(cursor, store);

            if (result.Status != UsnReadStatus.Ok)
            {
                if (work.Reads == 0)
                {
                    transaction.Rollback();
                    return TickOutcome.Skipped(ScanTier.Incremental, Explain(result), result.Deferral);
                }

                // The reads before this one are good, and so is the position they reached. The next
                // tick starts there and reports whatever is wrong.
                break;
            }

            cursor = result.Cursor;
            catchingUp = result.CatchingUp;

            var phase = Stopwatch.StartNew();
            var fanOut = IncrementalRepository.ApplyDeltas(connection, transaction, volumeId, result.Deltas);

            // Before the removals, while every directory this read touched can still be named.
            FollowTree(connection, transaction, volumeId, result);

            // After the deltas, never before: the files a deleted directory held were deleted in this
            // read too, and their deletions needed the directory in place to reach its ancestors.
            var removal = IncrementalRepository.RemoveDirectories(
                connection, transaction, volumeId, result.RemovedDirectories, DateTime.UtcNow);

            rollupMs += phase.ElapsedMilliseconds;
            work.Add(result, fanOut, removal);
        }
        while (options.MayReadAgain(catchingUp, clock.Elapsed, readClock.Elapsed));

        var recording = Stopwatch.StartNew();

        if (!_baselineRead)
        {
            _baseline = IncrementalRepository.LastBaseline(connection, volumeId);
            _baselineRead = true;
        }

        // Every tick is a snapshot, so the timeline is a continuous series rather than a few points
        // wherever a baseline happened to run. Events hang off it.
        var snapshotId = IncrementalRepository.CreateIncrementalSnapshot(
            connection, transaction, volumeId, DateTime.UtcNow,
            (long)clock.Elapsed.TotalMilliseconds, Volume.FreeBytes, _baseline?.InaccessibleCount ?? 0);

        // Only the directories the rollup just touched can have drifted, so only those are
        // considered — everything else on the volume is unchanged by definition and costs nothing
        // to skip. This is what replaced writing all 5,740 qualifying directories every tick.
        var historyRows = DirectoryHistoryRepository.Record(
            connection, transaction, volumeId, DateTime.UtcNow,
            work.Touched,
            settings.HistoryBandBytes);

        var historyMs = recording.ElapsedMilliseconds;

        recording.Restart();
        var changes = Attribute(work.Deltas, settings);

        if (changes.Count > 0)
        {
            IncrementalRepository.WriteEvents(
                connection, transaction, volumeId, snapshotId, DateTime.UtcNow, changes);
        }

        var eventMs = recording.ElapsedMilliseconds;

        // Out of the cached tree only now, so this tick's attribution could still name them.
        foreach (var dirId in work.RemovedDirectories)
        {
            _tree?.Remove(dirId);
        }

        // The cursor is committed with the data it describes. Committing it separately would let a
        // crash between the two skip those records permanently, which corrupts history with no
        // error to notice.
        IncrementalRepository.SaveCursor(connection, transaction, volumeId, cursor);

        var overcount = Overcount(connection, transaction, volumeId, snapshotId);

        recording.Restart();
        transaction.Commit();
        var commitMs = recording.ElapsedMilliseconds;

        clock.Stop();

        return new TickOutcome
        {
            Tier = ScanTier.Incremental,
            Ran = true,
            RecordsRead = work.RecordsRead,
            JournalReads = work.Reads,
            MetadataReads = work.MetadataReads,
            DirectoryChanges = work.DirectoryChanges,
            CatchingUp = catchingUp,
            Duration = clock.Elapsed,
            JournalRead = work.JournalRead,
            Apply = work.Apply,
            Metadata = work.Metadata,
            Store = work.Store,
            RollupMs = rollupMs,
            RollupFanOut = work.FanOut,
            Seeds = work.Deltas,
            HistoryMs = historyMs,
            HistoryRows = historyRows,
            EventMs = eventMs,
            CommitMs = commitMs,
            Changes = changes,
            OvercountBytes = overcount,
        };
    }

    /// <summary>How far this tick's recorded total has drifted above the volume since the baseline.</summary>
    private long? Overcount(SqliteConnection connection, SqliteTransaction transaction, long volumeId, long snapshotId)
    {
        if (_baseline is not { } baseline || Volume.TotalBytes <= 0)
        {
            return null;
        }

        return RollupDrift.Overcount(
            IncrementalRepository.RecordedOnDisk(connection, transaction, snapshotId),
            Volume.UsedBytes,
            baseline.OnDisk,
            Volume.TotalBytes - baseline.FreeBytes);
    }

    /// <summary>
    /// Brings the cached directory tree up to what the store holds after one read of the journal.
    /// </summary>
    /// <remarks>
    /// After each read rather than once a tick, and before that read's removals are applied: a
    /// directory created in one read and deleted in the next is gone from the store by the end.
    /// </remarks>
    private void FollowTree(
        SqliteConnection connection, SqliteTransaction transaction, long volumeId, Tier2Result result)
    {
        if (result.Deltas.Count == 0 && result.MovedDirectories.Count == 0)
        {
            return;
        }

        var tree = _tree ??= IncrementalRepository.LoadDirectoryTree(connection, volumeId);

        if (tree.Count == 0)
        {
            return;
        }

        // A moved directory's cached node still has its old parent and name. Dropping it lets it be
        // read back as it now stands. Its descendants keep their cached depth, which is stale by the
        // size of the move but still above zero, and paths are built by following parents to the
        // root, so they come out right.
        foreach (var dirId in result.MovedDirectories)
        {
            tree.Remove(dirId);
        }

        // Directories this tick has just discovered are not in the cached tree, and the attribution
        // engine drops a delta whose directory it cannot find. Stitching them on first is what makes
        // a fresh game install visible in the feed instead of only in the totals.
        IncrementalRepository.AddMissingNodes(
            connection, transaction, volumeId, tree, result.Deltas.Keys.Concat(result.MovedDirectories));
    }

    /// <summary>Turns this tick's deltas into the rows the events feed shows.</summary>
    private IReadOnlyList<AttributedChange> Attribute(
        IReadOnlyDictionary<long, DirectoryDelta> deltas, StrataSettings settings)
    {
        if (deltas.Count == 0 || _tree is not { Count: > 0 } tree)
        {
            return [];
        }

        var rootId = tree.Values.FirstOrDefault(n => n.Depth == 0)?.Id ?? 5;
        var prefix = Volume.DriveLetter ?? Volume.GuidPath;

        // Strata's own database sits on a watched volume and is rewritten by every tick, so without
        // this it is permanently the loudest thing in its own feed — a 450 MB file churning on a
        // fifteen-minute cycle drowns out whatever the user actually did.
        //
        // Filtered from attribution only, not from the rollup: the database occupies real disk and
        // should still appear in totals and in the treemap. It is noise in the change log, not a lie
        // in the accounting.
        var reportable = PathExclusions.Filter(
            deltas, tree, prefix, Exclusions.ForEvents(settings));

        if (reportable.Count == 0)
        {
            return [];
        }

        return DiffEngine.Attribute(tree, rootId, reportable, prefix, new DiffOptions
        {
            MinimumDeltaBytes = settings.EventFloorBytes,
        });
    }

    /// <summary>
    /// What the scheduler can do about a gate decision.
    /// </summary>
    /// <remarks>
    /// The split that keeps the first non-negotiable intact. A busy machine is a bad moment, and
    /// after enough bad moments in a row a millisecond of journal reading is worth more than the
    /// moment is worth protecting. A game on screen is not a bad moment, it is the case the whole
    /// resource budget exists for, and it is never overridden.
    /// </remarks>
    internal static DeferralKind KindOf(DeferralReason reason) => reason switch
    {
        DeferralReason.Fullscreen or DeferralReason.Presenting => DeferralKind.Presentation,
        DeferralReason.CpuBusy or DeferralReason.UserActive => DeferralKind.Busy,
        DeferralReason.Paused => DeferralKind.Paused,
        _ => DeferralKind.NeedsPerson,
    };

    private static string Detail(GateDecision decision)
        => string.IsNullOrEmpty(decision.Detail) ? "" : $" ({decision.Detail})";

    private static string Explain(Tier2Result result)
        => result.Status switch
        {
            UsnReadStatus.JournalNotActive =>
                "no change journal; run 'strata enable-journal' elevated to create one",
            UsnReadStatus.JournalInvalidated =>
                "journal reset or cursor trimmed; a full baseline is needed",
            UsnReadStatus.AccessDenied => "journal not readable",
            _ => $"journal read failed ({result.Status})",
        };

    public void Dispose()
    {
        (_journal as IDisposable)?.Dispose();
        (_metadata as IDisposable)?.Dispose();
    }

    /// <summary>What every read of the journal in one tick added up to.</summary>
    private sealed class TickWork
    {
        private readonly Dictionary<long, DirectoryDelta> _deltas = [];
        private readonly Dictionary<long, DirectoryDelta> _fanOut = [];
        private readonly HashSet<long> _touched = [];

        internal IReadOnlyDictionary<long, DirectoryDelta> Deltas => _deltas;

        internal IReadOnlyDictionary<long, DirectoryDelta> FanOut => _fanOut;

        /// <summary>Every directory whose subtree total moved, by a change or by a removal.</summary>
        internal IReadOnlyCollection<long> Touched => _touched;

        internal List<long> RemovedDirectories { get; } = [];

        internal int Reads { get; private set; }

        internal int RecordsRead { get; private set; }

        internal int MetadataReads { get; private set; }

        internal int DirectoryChanges { get; private set; }

        internal TimeSpan JournalRead { get; private set; }

        internal TimeSpan Apply { get; private set; }

        internal TimeSpan Metadata { get; private set; }

        internal TimeSpan Store { get; private set; }

        internal void Add(Tier2Result result, RollupFanOut fanOut, RollupFanOut removal)
        {
            Merge(_deltas, result.Deltas);
            Merge(_fanOut, fanOut.Touched);

            _touched.UnionWith(fanOut.Touched.Keys);
            _touched.UnionWith(removal.Touched.Keys);

            RemovedDirectories.AddRange(result.RemovedDirectories);

            Reads++;
            RecordsRead += result.RecordsRead;
            MetadataReads += result.MetadataReads;
            DirectoryChanges += result.DirectoryChanges;
            JournalRead += result.JournalReadDuration;
            Apply += result.ApplyDuration;
            Metadata += result.MetadataDuration;
            Store += result.StoreDuration;
        }

        private static void Merge(
            Dictionary<long, DirectoryDelta> into, IReadOnlyDictionary<long, DirectoryDelta> from)
        {
            foreach (var (dirId, delta) in from)
            {
                into[dirId] = into.TryGetValue(dirId, out var existing) ? existing + delta : delta;
            }
        }
    }
}
