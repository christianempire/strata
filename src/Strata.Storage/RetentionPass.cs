using System.Diagnostics;
using System.Globalization;
using Microsoft.Data.Sqlite;
using Strata.Core.Retention;

namespace Strata.Storage;

/// <summary>
/// One retention pass, done a slice at a time so it can stop between any two of them.
/// </summary>
/// <remarks>
/// It used to be one statement in one transaction, documented at 2.4 s when the history held 3.9M
/// rows. At 15.4M it averaged 40 s and reached 67, with no way to stop it once started, on a machine
/// where a game may start at any moment. A slice is about 100,000 rows and takes around a tenth of a
/// second.
/// <para>
/// Slices are ranges of directories, never parts of one, and each is its own transaction. Thinning
/// depends only on a directory's own rows, so a pass abandoned halfway leaves every directory either
/// thinned or untouched, and one resumed an hour later finishes the same job.
/// </para>
/// </remarks>
public sealed class RetentionPass
{
    /// <summary>
    /// Rows read per slice, give or take the directory the slice ends on.
    /// </summary>
    public const int DefaultSliceRows = 100_000;

    private readonly RetentionTiers _tiers;
    private readonly DateTime _nowUtc;
    private readonly RetentionHorizons _horizons;
    private readonly bool _dryRun;
    private readonly int _sliceRows;

    private long _volumeId = long.MinValue;
    private long _afterDirId = long.MinValue;
    private bool _volumeOpen;
    private int _historyRemoved;
    private int _scanLogRemoved;
    private TimeSpan _worked;

    /// <param name="nowUtc">
    /// What to treat as the present, fixed for the whole pass however long it is spread over.
    /// </param>
    public RetentionPass(
        RetentionTiers tiers, DateTime nowUtc, bool dryRun = false, int sliceRows = DefaultSliceRows)
    {
        ArgumentNullException.ThrowIfNull(tiers);
        ArgumentOutOfRangeException.ThrowIfLessThan(sliceRows, 1);

        _tiers = tiers;
        _nowUtc = nowUtc;
        _horizons = RetentionHorizons.From(nowUtc, tiers);
        _dryRun = dryRun;
        _sliceRows = sliceRows;
    }

    public bool Finished { get; private set; }

    /// <summary>What the pass has done so far. <see cref="RetentionResult.Duration"/> is time spent working.</summary>
    public RetentionResult Result => new()
    {
        HistoryRemoved = _historyRemoved,
        ScanLogRemoved = _scanLogRemoved,
        Duration = _worked,
        DryRun = _dryRun,
    };

    /// <summary>
    /// Works until the pass is finished or <paramref name="mayContinue"/> says to stop.
    /// </summary>
    /// <param name="mayContinue">Asked between slices, never before the first.</param>
    /// <returns>True once there is nothing left to do.</returns>
    public bool Run(SqliteConnection connection, Func<bool> mayContinue)
    {
        ArgumentNullException.ThrowIfNull(connection);
        ArgumentNullException.ThrowIfNull(mayContinue);

        while (!Finished)
        {
            var clock = Stopwatch.StartNew();

            try
            {
                Step(connection);
            }
            finally
            {
                _worked += clock.Elapsed;
            }

            if (!Finished && !mayContinue())
            {
                return false;
            }
        }

        return true;
    }

    private void Step(SqliteConnection connection)
    {
        if (!_volumeOpen)
        {
            if (NextVolume(connection) is not { } volumeId)
            {
                _scanLogRemoved = PruneScanLog(connection);
                Finished = true;
                return;
            }

            _volumeId = volumeId;
            _afterDirId = long.MinValue;
            _volumeOpen = true;
        }

        var last = SliceEnd(connection);

        _historyRemoved += Downsample(connection, last ?? long.MaxValue);

        // Advanced only once the slice is committed, so one that throws is done again, not skipped.
        if (last is { } end)
        {
            _afterDirId = end;
        }
        else
        {
            _volumeOpen = false;
        }
    }

    /// <summary>The next volume with any history. A seek on the primary key, not a scan.</summary>
    private long? NextVolume(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = "SELECT MIN(volume_id) FROM dir_history WHERE volume_id > $v;";
        command.Parameters.AddWithValue("$v", _volumeId);

        return command.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>The last directory of the slice, or null when the rest of the volume fits in one.</summary>
    private long? SliceEnd(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();
        command.CommandText = """
            SELECT dir_id FROM dir_history
            WHERE volume_id = $v AND dir_id > $after
            ORDER BY dir_id, taken_unix LIMIT 1 OFFSET $rows;
            """;

        command.Parameters.AddWithValue("$v", _volumeId);
        command.Parameters.AddWithValue("$after", _afterDirId);
        command.Parameters.AddWithValue("$rows", _sliceRows);

        return command.ExecuteScalar() is long id ? id : null;
    }

    /// <summary>
    /// Keeps the newest measurement per directory per bucket, for everything in the slice that is
    /// past the full-resolution window.
    /// </summary>
    /// <remarks>
    /// Buckets are aligned to the epoch by the integer division, not to the moment this runs, so a
    /// row lands in the same bucket whenever the pass happens. A bucket that moved with the clock
    /// would thin a different set every night and walk every directory down to one row over a few
    /// months.
    /// <para>
    /// A directory's rows are read in time order, which is the order they are stored in, and buckets
    /// follow time. So a row is redundant exactly when the next one is in its bucket, and nothing has
    /// to be sorted to know it.
    /// </para>
    /// <para>
    /// The tier is compared alongside the bucket start. Without it, an hourly bucket starting at
    /// midnight and a daily bucket starting at the same midnight — which happens to rows either side
    /// of a tier boundary — would be treated as one bucket and thin a row that belongs to neither.
    /// </para>
    /// <para>
    /// Reading every row is deliberate. The predicate is on <c>taken_unix</c>, which the primary key
    /// <c>(volume_id, dir_id, taken_unix)</c> does not lead with. An index on time would cost 19.1
    /// bytes a row — a 72% overhead on the fastest-growing table in the schema, measured in
    /// docs/STORAGE-MODEL.md — to speed up something that runs once a night.
    /// </para>
    /// </remarks>
    private int Downsample(SqliteConnection connection, long lastDirId)
    {
        const string Doomed = """
            SELECT volume_id, dir_id, taken_unix FROM (
                SELECT volume_id, dir_id, taken_unix, tier, bucket,
                       LEAD(tier)   OVER newer AS next_tier,
                       LEAD(bucket) OVER newer AS next_bucket
                FROM (
                    SELECT volume_id, dir_id, taken_unix,
                           CASE WHEN taken_unix >= $hourly THEN 1
                                WHEN taken_unix >= $daily  THEN 2
                                ELSE 3 END AS tier,
                           CASE WHEN taken_unix >= $hourly THEN taken_unix / 3600 * 3600
                                WHEN taken_unix >= $daily  THEN taken_unix / 86400 * 86400
                                ELSE taken_unix / 604800 * 604800 END AS bucket
                    FROM dir_history
                    WHERE volume_id = $v AND dir_id > $after AND dir_id <= $last
                      AND taken_unix < $full AND taken_unix >= 0
                )
                WINDOW newer AS (PARTITION BY volume_id, dir_id ORDER BY taken_unix)
            ) WHERE next_tier = tier AND next_bucket = bucket
            """;

        using var command = connection.CreateCommand();

        command.CommandText = _dryRun
            ? $"SELECT COUNT(*) FROM ({Doomed});"
            : $"DELETE FROM dir_history WHERE (volume_id, dir_id, taken_unix) IN ({Doomed});";

        command.Parameters.AddWithValue("$v", _volumeId);
        command.Parameters.AddWithValue("$after", _afterDirId);
        command.Parameters.AddWithValue("$last", lastDirId);
        command.Parameters.AddWithValue("$full", _horizons.FullFromUnix);
        command.Parameters.AddWithValue("$hourly", _horizons.HourlyFromUnix);
        command.Parameters.AddWithValue("$daily", _horizons.DailyFromUnix);

        return CountOrExecute(command);
    }

    /// <summary>
    /// Drops audit rows past their horizon outright.
    /// </summary>
    /// <remarks>
    /// Deleted rather than thinned, because nothing reads the scan log as a series: no query asks
    /// what the log said at time T, so no row is load-bearing for a later one. That is the property
    /// <c>dir_history</c> does not have, and the reason these are two different statements rather
    /// than one shared helper.
    /// </remarks>
    private int PruneScanLog(SqliteConnection connection)
    {
        using var command = connection.CreateCommand();

        command.CommandText = _dryRun
            ? "SELECT COUNT(*) FROM scan_log WHERE when_utc < $before;"
            : "DELETE FROM scan_log WHERE when_utc < $before;";

        command.Parameters.AddWithValue("$before", _nowUtc.AddDays(-_tiers.ScanLogDays).ToString("O"));

        return CountOrExecute(command);
    }

    private int CountOrExecute(SqliteCommand command)
        => _dryRun
            ? Convert.ToInt32(command.ExecuteScalar() ?? 0, CultureInfo.InvariantCulture)
            : command.ExecuteNonQuery();
}
