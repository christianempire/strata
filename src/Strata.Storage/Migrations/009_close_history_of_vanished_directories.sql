-- Close the history of directories that vanished across a baseline.
--
-- A tick that sees a directory deleted writes a zero for it. A baseline did not: it rebuilt
-- dir_totals without the directory and said nothing in the history, so "the latest row at or before
-- T" went on answering with the size it last had, for every T since. 312,142 directories on E: were
-- in that state, and a past view of E:\GamcoreGames showed 0.7 GB holding 1,900 GB of subfolders.
--
-- DirectoryHistoryRepository.WriteAnchor writes the zero from now on. This writes the ones it would
-- have written: dated at the first baseline after the directory's last measurement, which is the
-- first scan that did not find it. When it was really deleted, between those two, was not recorded.
--
-- A directory with no later baseline is left alone, as is one already closed at zero.
INSERT OR REPLACE INTO dir_history (volume_id, dir_id, taken_unix, subtree_bytes, subtree_files)
WITH
baselines AS MATERIALIZED (
    SELECT volume_id, CAST(strftime('%s', substr(taken_utc, 1, 19)) AS INTEGER) AS taken_unix
    FROM snapshots WHERE scan_tier = 1
),
vanished AS MATERIALIZED (
    SELECT n.volume_id, n.dir_id,
           (SELECT MAX(h.taken_unix) FROM dir_history h
            WHERE h.volume_id = n.volume_id AND h.dir_id = n.dir_id) AS last_unix
    FROM dir_names n
    WHERE NOT EXISTS (SELECT 1 FROM dir_totals d
                      WHERE d.volume_id = n.volume_id AND d.dir_id = n.dir_id)
),
closed AS MATERIALIZED (
    SELECT v.volume_id, v.dir_id,
           (SELECT MIN(b.taken_unix) FROM baselines b
            WHERE b.volume_id = v.volume_id AND b.taken_unix > v.last_unix) AS gone_unix
    FROM vanished v
    JOIN dir_history h
      ON h.volume_id = v.volume_id AND h.dir_id = v.dir_id AND h.taken_unix = v.last_unix
    WHERE h.subtree_bytes <> 0 OR h.subtree_files <> 0
)
SELECT volume_id, dir_id, gone_unix, 0, 0 FROM closed WHERE gone_unix IS NOT NULL;
