using Strata.Core.Model;
using Strata.Core.Scanning;

namespace Strata.Tests.Fakes;

/// <summary>A scripted change journal.</summary>
internal sealed class FakeUsnJournal : IUsnJournal
{
    private readonly List<UsnChange> _changes = [];

    internal UsnReadStatus Status { get; set; } = UsnReadStatus.Ok;

    internal ulong JournalId { get; set; } = 42;

    internal long NextUsn { get; set; } = 1000;

    internal int LastMaxRecords { get; private set; }

    internal FakeUsnJournal Add(UsnChange change)
    {
        _changes.Add(change);
        return this;
    }

    public UsnJournalState? TryGetState() => new(JournalId, 0, NextUsn);

    public UsnReadResult Read(UsnCursor cursor, int maxRecords)
    {
        LastMaxRecords = maxRecords;

        if (Status != UsnReadStatus.Ok)
        {
            return new UsnReadResult { Status = Status };
        }

        var taken = _changes.Count <= maxRecords ? _changes : _changes.GetRange(0, maxRecords);

        return new UsnReadResult
        {
            Status = UsnReadStatus.Ok,
            Changes = taken,
            NextUsn = NextUsn,
            JournalId = JournalId,
            MoreAvailable = _changes.Count > maxRecords,
        };
    }
}

/// <summary>An in-memory filesystem answering "how big is this now".</summary>
internal sealed class FakeMetadataReader : IFileMetadataReader, IFilePathResolver
{
    private readonly Dictionary<long, FileMetadata> _files = [];
    private readonly Dictionary<long, string> _paths = [];
    private readonly HashSet<long> _locked = [];

    internal int ReadCount { get; private set; }

    internal FakeMetadataReader Set(
        long fileId, long size, int linkCount = 1, string? path = null, long? onDisk = null)
    {
        _files[fileId] = new FileMetadata(size, onDisk ?? size, 0x80, DateTime.UnixEpoch, linkCount);

        if (path is not null)
        {
            _paths[fileId] = path;
        }

        return this;
    }

    /// <summary>Removes a file, as a deletion between the journal record and our read would.</summary>
    internal FakeMetadataReader Remove(long fileId)
    {
        _files.Remove(fileId);
        _paths.Remove(fileId);
        return this;
    }

    /// <summary>Makes a file refuse to open, as the page file does.</summary>
    internal FakeMetadataReader Lock(long fileId)
    {
        _locked.Add(fileId);
        return this;
    }

    public FileReadStatus ReadById(long fileId, out FileMetadata metadata)
    {
        ReadCount++;
        metadata = default;

        return _locked.Contains(fileId) ? FileReadStatus.Unreadable
            : _files.TryGetValue(fileId, out metadata) ? FileReadStatus.Ok
            : FileReadStatus.Gone;
    }

    public bool TryGetPath(long fileId, out string volumeRelativePath)
        => _paths.TryGetValue(fileId, out volumeRelativePath!) || Fail(out volumeRelativePath);

    private static bool Fail(out string value)
    {
        value = "";
        return false;
    }
}

/// <summary>An in-memory implementation of the recorded volume state.</summary>
internal sealed class FakeFileStateStore : IFileStateStore
{
    private readonly Dictionary<(long Parent, string Name), StoredEntry> _entries = [];
    private readonly Dictionary<long, StoredDirectory> _directories = [];

    internal IReadOnlyCollection<StoredEntry> Entries => _entries.Values;

    internal IReadOnlyDictionary<long, StoredDirectory> Directories => _directories;

    internal FakeFileStateStore WithDirectory(long id)
        => WithDirectory(id, new StoredDirectory(5, $"dir{id}", 0, 0, 0, 0));

    internal FakeFileStateStore WithDirectory(long id, StoredDirectory directory)
    {
        _directories[id] = directory;
        return this;
    }

    internal FakeFileStateStore WithEntry(StoredEntry entry)
    {
        _entries[(entry.ParentId, entry.Name)] = entry;
        return this;
    }

    public bool TryGetEntry(long parentId, string name, out StoredEntry entry)
        => _entries.TryGetValue((parentId, name), out entry);

    public IReadOnlyList<StoredEntry> GetEntriesByFileId(long fileId)
        => _entries.Values.Where(e => e.FileId == fileId).ToList();

    public void Upsert(in StoredEntry entry) => _entries[(entry.ParentId, entry.Name)] = entry;

    public void Delete(long parentId, string name) => _entries.Remove((parentId, name));

    public bool DirectoryExists(long directoryId) => _directories.ContainsKey(directoryId);

    /// <summary>Walks names from the root, which is directory 5 here as in every test.</summary>
    public bool TryFindDirectory(string volumeRelativePath, out long directoryId)
    {
        directoryId = 5;

        foreach (var name in volumeRelativePath.Split('\\', StringSplitOptions.RemoveEmptyEntries))
        {
            var parent = directoryId;
            var child = _directories.FirstOrDefault(d => d.Value.ParentId == parent && d.Value.Name == name);

            if (child.Value.Name is null)
            {
                return false;
            }

            directoryId = child.Key;
        }

        return true;
    }

    public void AddDirectory(long directoryId, long parentId, string name)
        => _directories.TryAdd(directoryId, new StoredDirectory(parentId, name, 0, 0, 0, 0));

    public bool TryGetDirectory(long directoryId, out StoredDirectory directory)
        => _directories.TryGetValue(directoryId, out directory);

    public void MoveDirectory(long directoryId, long parentId, string name)
        => _directories[directoryId] = _directories[directoryId] with { ParentId = parentId, Name = name };
}
