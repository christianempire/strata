using Microsoft.Data.Sqlite;
using Strata.Core.Model;
using Strata.Core.Rollup;
using Strata.Core.Scanning;
using Strata.Host.Scanning;
using Strata.Storage;
using Strata.Tests.Fakes;

namespace Strata.Tests;

/// <summary>A whole tick, against a real database and a scripted volume.</summary>
public sealed class VolumeWatcherTests : IDisposable
{
    private const long MB = 1024 * 1024;
    private const long RootDirId = 5;

    private readonly string _directory;
    private readonly StrataDatabase _database;
    private readonly SqliteConnection _connection;
    private readonly long _volumeId;

    public VolumeWatcherTests()
    {
        _directory = Path.Combine(Path.GetTempPath(), "strata-watch-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_directory);

        _database = new StrataDatabase(Path.Combine(_directory, "test.db"));
        _database.Migrate();

        _connection = _database.Open();
        _volumeId = VolumeRepository.Upsert(_connection, Volume());
    }

    public void Dispose()
    {
        _connection.Dispose();
        SqliteConnection.ClearAllPools();

        try
        {
            Directory.Delete(_directory, recursive: true);
        }
        catch (IOException)
        {
            // Leaving a temp database behind is not worth failing a run over.
        }
    }

    /// <summary>
    /// A backlog of several reads is drained in one tick when the reads are quick, and is still one
    /// tick: one snapshot, and the position it reached.
    /// </summary>
    [Fact]
    public void ATickThatIsBehindReadsUntilItIsNot()
    {
        WriteBaseline(inaccessible: 0);

        var journal = new FakeCircularJournal { Capacity = 100_000 };
        SaveCursor(Position(journal));
        journal.Churn(3_500);

        var outcome = Tick(journal, new StrataSettings { MaxRecordsPerTick = 1_000 });

        Assert.True(outcome.Ran);
        Assert.False(outcome.CatchingUp);
        Assert.Equal(4, outcome.JournalReads);
        Assert.Equal(3_500, outcome.RecordsRead);
        Assert.Equal(1, Scalar("SELECT COUNT(*) FROM snapshots WHERE scan_tier = 2;"));
        Assert.Equal(Position(journal), IncrementalRepository.GetCursor(_connection, _volumeId));

        // 256 distinct files of a kilobyte, however many reads they were spread over.
        Assert.Equal(
            256 * 1024,
            Scalar($"SELECT subtree_bytes FROM dir_totals WHERE dir_id = {RootDirId};"));
        Assert.Equal(256 * 1024, Scalar("SELECT COALESCE(SUM(logical_size), 0) FROM files;"));
    }

    /// <summary>
    /// A tick reads no directories, so it repeats what the last baseline could not. Recording none
    /// had the Overview say that nothing was unreadable on a volume with 364 that were.
    /// </summary>
    [Fact]
    public void ATickRepeatsHowManyDirectoriesTheBaselineCouldNotRead()
    {
        WriteBaseline(inaccessible: 364);

        var journal = new FakeCircularJournal { Capacity = 1_000 };
        SaveCursor(Position(journal));

        Assert.True(Tick(journal, new StrataSettings()).Ran);
        Assert.Equal(364, Scalar("SELECT inaccessible_count FROM snapshots WHERE scan_tier = 2;"));
    }

    [Fact]
    public void ATickAfterAnUnfinishedBaselineChangesNothingAndAsksForAnother()
    {
        WriteBaseline(inaccessible: 0);
        SaveCursor(UsnCursor.Unresumable);

        var journal = new FakeCircularJournal { Capacity = 1_000 };
        journal.Churn(50);

        var outcome = Tick(journal, new StrataSettings());

        Assert.False(outcome.Ran);
        Assert.Equal(DeferralKind.NeedsBaseline, outcome.Kind);
        Assert.Equal(0, Scalar("SELECT COUNT(*) FROM files;"));
    }

    // --- fixtures ---------------------------------------------------------------------------

    private static UsnCursor Position(FakeCircularJournal journal)
    {
        var state = journal.TryGetState()!.Value;

        return new UsnCursor(state.JournalId, state.NextUsn);
    }

    private TickOutcome Tick(IUsnJournal journal, StrataSettings settings)
    {
        using var watcher = new VolumeWatcher(Volume(), _database, journal, new KilobyteFiles());

        return watcher.Tick(new OpenGate(), settings);
    }

    private void SaveCursor(UsnCursor cursor)
    {
        using var transaction = _connection.BeginTransaction();
        IncrementalRepository.SaveCursor(_connection, transaction, _volumeId, cursor);
        transaction.Commit();
    }

    private void WriteBaseline(int inaccessible)
    {
        var rollup = RollupEngine.Compute(
            new Dictionary<long, DirectoryNode> { [RootDirId] = new(RootDirId, RootDirId, "") }, RootDirId);

        var started = DateTime.UtcNow.AddMinutes(-30);

        SnapshotWriter.Write(_connection, _volumeId, new ScanResult
        {
            Volume = Volume(),
            Tier = ScanTier.Full,
            StartedUtc = started,
            Duration = TimeSpan.FromSeconds(3),
            Rollup = rollup,
            FileCount = 0,
            DirectoryCount = 1,
            Inaccessible = new Dictionary<DirectoryEnumerationError, int>
            {
                [DirectoryEnumerationError.AccessDenied] = inaccessible,
            },
        });

        DirectoryHistoryRepository.MergeNames(_connection, null, _volumeId, started);
        DirectoryHistoryRepository.WriteAnchor(_connection, null, _volumeId, started);
        IncrementalRepository.MarkBaseline(_connection, _volumeId, started);
    }

    private long Scalar(string sql)
    {
        using var command = _connection.CreateCommand();
        command.CommandText = sql;
        return Convert.ToInt64(command.ExecuteScalar(), System.Globalization.CultureInfo.InvariantCulture);
    }

    private static VolumeIdentity Volume() => new()
    {
        GuidPath = @"\\?\Volume{44444444-4444-4444-4444-444444444444}\",
        DriveLetter = "T:",
        Label = "Test",
        FileSystem = "NTFS",
        Kind = VolumeKind.Fixed,
        TotalBytes = 10_000 * MB,
        FreeBytes = 9_000 * MB,
    };

    private sealed class KilobyteFiles : IFileMetadataReader
    {
        public FileReadStatus ReadById(long fileId, out FileMetadata metadata)
        {
            metadata = new FileMetadata(1024, 1024, 0x80, DateTime.UnixEpoch, 1);
            return FileReadStatus.Ok;
        }
    }

    private sealed class OpenGate : IScanGate
    {
        public GateDecision CanScan(ScanTier tier) => GateDecision.Allow;
    }
}
