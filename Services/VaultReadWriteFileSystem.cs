using System.Globalization;
using System.IO.Enumeration;
using System.Text;
using System.Security.AccessControl;
using DokanNet;
using DokanFileAccess = DokanNet.FileAccess;

namespace ProtectedApp.Services;

internal sealed class VaultReadWriteFileSystem : IDokanOperations, IDisposable
{
    private const DokanFileAccess WriteAccess = DokanFileAccess.WriteData | DokanFileAccess.AppendData
        | DokanFileAccess.WriteExtendedAttributes | DokanFileAccess.WriteAttributes | DokanFileAccess.Delete
        | DokanFileAccess.DeleteChild | DokanFileAccess.ChangePermissions | DokanFileAccess.SetOwnership
        | DokanFileAccess.GenericWrite | DokanFileAccess.GenericAll;
    private const long Capacity = 1024L * 1024 * 1024;
    private const int MaximumEntries = 20_000;
    private const int BlockSize = 64 * 1024;
    private readonly VaultFormatV3.OpenedVault _opened;
    private readonly Dictionary<string, Node> _nodes = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, List<Node>> _children = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, FileInformation[]> _unfilteredDirectoryEntries =
        new(StringComparer.OrdinalIgnoreCase);
    private readonly object _sync = new();
    private readonly SemaphoreSlim _journalGate = new(1, 1);
    private readonly Action? _activityObserved;
    private readonly bool _writeProtected;
    private long _changeVersion;
    private int _journalSaveQueued;

    public VaultReadWriteFileSystem(VaultFormatV3.OpenedVault opened, Action? activityObserved = null,
        bool writeProtected = false)
    {
        _opened = opened;
        _activityObserved = activityObserved;
        _writeProtected = writeProtected;
        _nodes[string.Empty] = new Node(string.Empty, true, 0, DateTime.UtcNow, DateTime.UtcNow, true,
            string.Empty, 0);
        foreach (var entry in opened.Index.Entries)
        {
            var path = NormalizePath(entry.Path);
            EnsureParents(path);
            _nodes[path] = new Node(path, entry.IsDirectory, entry.Length, entry.CreationUtc,
                entry.LastWriteUtc, true, path, entry.Length);
        }
        RebuildChildren();
    }

    public bool HasChanges { get; private set; }
    public bool NeedsJournal { get; private set; }
    public Func<Task>? JournalWriter { get; set; }
    public async Task SaveJournalAsync()
    {
        if (!NeedsJournal || JournalWriter is null) return;
        await _journalGate.WaitAsync();
        try
        {
            var writer = JournalWriter;
            if (!NeedsJournal || writer is null) return;
            long version;
            lock (_sync) version = _changeVersion;
            await writer();
            lock (_sync)
            {
                if (_changeVersion == version) NeedsJournal = false;
            }
        }
        finally { _journalGate.Release(); }
    }

    private void QueueJournalSave()
    {
        if (!NeedsJournal || JournalWriter is null || Interlocked.Exchange(ref _journalSaveQueued, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                // Explorer closes several metadata handles for one visible
                // save. Coalescing them prevents each close from blocking the
                // editor while the encrypted recovery journal is rebuilt.
                await Task.Delay(250).ConfigureAwait(false);
                await SaveJournalAsync().ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                // Recoverable by design: NeedsJournal stays set, so
                // FlushFileBuffers and the final lock both retry, and a failure
                // there is surfaced to the user instead of being swallowed.
                // Record it anyway - a journal that only ever succeeds on the
                // retry is invisible otherwise, which makes an intermittent
                // disk or antivirus problem impossible to investigate.
                AppDiagnosticLog.Append("vault-journal.log",
                    $"{DateTimeOffset.Now:O} No se pudo guardar el diario en segundo plano " +
                    $"({ex.GetType().Name}: {ex.Message}). Se reintentará al vaciar o al bloquear.{Environment.NewLine}");
            }
            finally { Interlocked.Exchange(ref _journalSaveQueued, 0); }
        });
    }

    // Dokany invokes Cleanup/FlushFileBuffers while its instance is being
    // disposed. Do not synchronously create a journal from those callbacks:
    // the final unmount already created one and will commit the vault itself.
    public void SuspendJournalCallbacks() => JournalWriter = null;

    public IReadOnlyList<VaultFormatV3.VirtualEntrySource> CreateSnapshot() =>
        CreateSnapshot(copyModifiedBlocks: true);

    /// <summary>
    /// Produces the final commit view after Dokany has stopped dispatching
    /// file-system calls. The caller must not mutate this instance until the
    /// resulting streams have been consumed.
    /// </summary>
    internal IReadOnlyList<VaultFormatV3.VirtualEntrySource> CreateCommitSnapshot() =>
        CreateSnapshot(copyModifiedBlocks: false);

    private IReadOnlyList<VaultFormatV3.VirtualEntrySource> CreateSnapshot(bool copyModifiedBlocks)
    {
        lock (_sync)
        {
            return _nodes.Values.Where(node => node.Path.Length > 0)
                .OrderBy(node => node.Path, StringComparer.OrdinalIgnoreCase)
                .Select(node => SnapshotNode.From(node, copyModifiedBlocks))
                .Select(node => new VaultFormatV3.VirtualEntrySource(node.Path, node.IsDirectory,
                    node.IsDirectory ? 0 : node.Length, node.CreationUtc, node.LastWriteUtc,
                    node.IsDirectory
                        ? () => Task.FromResult<Stream>(Stream.Null)
                        : () => Task.FromResult<Stream>(new OverlayReadStream(_opened, node))))
                .ToArray();
        }
    }

    public NtStatus CreateFile(string fileName, DokanFileAccess access, FileShare share, FileMode mode,
        FileOptions options, FileAttributes attributes, IDokanFileInfo info)
    {
        var path = NormalizePath(fileName);
        if (path.StartsWith('\0')) return NtStatus.ObjectNameInvalid;
        // Hiding the recycle area from the root listing is not enough on its
        // own: its names are derived from a timestamp and the original path, so
        // an application that guesses or remembers one could otherwise open the
        // retained copy directly and read or overwrite it. Refuse the handle
        // instead. Restore and discard go through the app's own API, which does
        // not pass through Dokany, so they are unaffected.
        if (IsRecyclePath(path)) return NtStatus.ObjectNameNotFound;
        if (_writeProtected && ((access & WriteAccess) != 0 || mode != FileMode.Open
                                || options.HasFlag(FileOptions.DeleteOnClose))) return NtStatus.AccessDenied;
        ReportActivity();
        lock (_sync)
        {
            var exists = _nodes.TryGetValue(path, out var node);
            if (!exists)
            {
                if (mode is FileMode.Open or FileMode.Truncate) return NtStatus.ObjectNameNotFound;
                var parent = GetParent(path);
                if (!_nodes.TryGetValue(parent, out var parentNode) || !parentNode.IsDirectory)
                    return NtStatus.ObjectPathNotFound;
                if (_nodes.Values.Count(existing => existing.Path.Length > 0) >= MaximumEntries)
                    return NtStatus.DiskFull;
                node = new Node(path, info.IsDirectory, 0, DateTime.UtcNow, DateTime.UtcNow, false,
                    null, 0);
                _nodes[path] = node;
                AddChild(node);
                MarkChanged();
            }
            else if (mode == FileMode.CreateNew)
            {
                return NtStatus.ObjectNameCollision;
            }

            if (node!.IsDirectory)
            {
                info.IsDirectory = true;
                info.Context = node;
                return NtStatus.Success;
            }
            if (mode is FileMode.Create or FileMode.Truncate)
            {
                node.Length = 0;
                node.OriginalReadableLength = 0;
                ClearBlocks(node);
                node.LastWriteUtc = DateTime.UtcNow;
                node.FromOriginal = false;
                MarkChanged();
            }
            info.Context = node;
            return NtStatus.Success;
        }
    }

    public void Cleanup(string fileName, IDokanFileInfo info)
    {
        if (info.DeletePending)
        {
            lock (_sync) RemovePath(NormalizePath(fileName), info.IsDirectory);
        }
        // Cleanup is issued for ordinary handle lifetime events. Do not block
        // the calling application on a full vault journal here; a real
        // FlushFileBuffers remains synchronous below and therefore durable.
        QueueJournalSave();
        info.Context = null;
    }

    public void CloseFile(string fileName, IDokanFileInfo info) => info.Context = null;

    public NtStatus ReadFile(string fileName, byte[] buffer, out int bytesRead, long offset, IDokanFileInfo info)
    {
        bytesRead = 0;
        try
        {
            ReportActivity();
            lock (_sync)
            {
                var requested = NormalizePath(fileName);
                if (IsRecyclePath(requested) || !_nodes.TryGetValue(requested, out var node))
                    return NtStatus.ObjectNameNotFound;
                if (node.IsDirectory || offset < 0) return NtStatus.InvalidParameter;
                if (offset >= node.Length) return NtStatus.Success;
                bytesRead = ReadNodeRange(node, buffer, 0, offset,
                    (int)Math.Min(buffer.Length, node.Length - offset));
                return NtStatus.Success;
            }
        }
        catch (InvalidDataException) { return NtStatus.DataError; }
        catch (IOException) { return NtStatus.Unsuccessful; }
    }

    public NtStatus WriteFile(string fileName, byte[] buffer, out int bytesWritten, long offset, IDokanFileInfo info)
    {
        bytesWritten = 0;
        if (_writeProtected) return NtStatus.AccessDenied;
        if (offset < 0) return NtStatus.InvalidParameter;
        ReportActivity();
        lock (_sync)
        {
            var requested = NormalizePath(fileName);
            if (IsRecyclePath(requested) || !_nodes.TryGetValue(requested, out var node))
                return NtStatus.ObjectNameNotFound;
            if (node.IsDirectory) return NtStatus.InvalidParameter;
            var nextLength = Math.Max(node.Length, offset + buffer.Length);
            if (nextLength > Capacity || UsedBytes() - node.Length + nextLength > Capacity)
                return NtStatus.DiskFull;
            WriteNodeRange(node, buffer, 0, offset, buffer.Length);
            node.Length = Math.Max(node.Length, offset + buffer.Length);
            node.LastWriteUtc = DateTime.UtcNow;
            bytesWritten = buffer.Length;
            MarkChanged();
            return NtStatus.Success;
        }
    }

    public NtStatus FlushFileBuffers(string fileName, IDokanFileInfo info)
    {
        if (!NeedsJournal || JournalWriter is null) return NtStatus.Success;
        try
        {
            SaveJournalAsync().GetAwaiter().GetResult();
            return NtStatus.Success;
        }
        catch (IOException) { return NtStatus.Unsuccessful; }
        catch (InvalidDataException) { return NtStatus.DataError; }
        catch (UnauthorizedAccessException) { return NtStatus.AccessDenied; }
    }

    public NtStatus GetFileInformation(string fileName, out FileInformation fileInfo, IDokanFileInfo info)
    {
        lock (_sync)
        {
            var requested = NormalizePath(fileName);
            if (IsRecyclePath(requested) || !_nodes.TryGetValue(requested, out var node))
            {
                fileInfo = new FileInformation();
                return NtStatus.ObjectNameNotFound;
            }
            fileInfo = ToInfo(node);
            return NtStatus.Success;
        }
    }

    public NtStatus FindFiles(string fileName, out IList<FileInformation> files, IDokanFileInfo info) =>
        FindFilesCore(fileName, null, out files);

    public NtStatus FindFilesWithPattern(string fileName, string searchPattern,
        out IList<FileInformation> files, IDokanFileInfo info) => FindFilesCore(fileName, searchPattern, out files);

    public NtStatus SetFileAttributes(string fileName, FileAttributes attributes, IDokanFileInfo info)
    {
        if (_writeProtected) return NtStatus.AccessDenied;
        var path = NormalizePath(fileName);
        lock (_sync)
        {
            if (IsRecyclePath(path)) return NtStatus.ObjectNameNotFound;
            return _nodes.ContainsKey(path) ? NtStatus.Success : NtStatus.ObjectNameNotFound;
        }
    }

    public NtStatus SetFileTime(string fileName, DateTime? creationTime, DateTime? lastAccessTime,
        DateTime? lastWriteTime, IDokanFileInfo info)
    {
        if (_writeProtected) return NtStatus.AccessDenied;
        lock (_sync)
        {
            var requested = NormalizePath(fileName);
            if (IsRecyclePath(requested) || !_nodes.TryGetValue(requested, out var node))
                return NtStatus.ObjectNameNotFound;
            if (creationTime.HasValue) node.CreationUtc = creationTime.Value.ToUniversalTime();
            if (lastWriteTime.HasValue) node.LastWriteUtc = lastWriteTime.Value.ToUniversalTime();
            MarkChanged();
            return NtStatus.Success;
        }
    }

    public NtStatus DeleteFile(string fileName, IDokanFileInfo info)
    {
        if (_writeProtected) return NtStatus.AccessDenied;
        lock (_sync)
        {
            var path = NormalizePath(fileName);
            if (IsRecyclePath(path)) return NtStatus.ObjectNameNotFound;
            return _nodes.TryGetValue(path, out var node) && !node.IsDirectory
                ? NtStatus.Success : NtStatus.ObjectNameNotFound;
        }
    }

    public NtStatus DeleteDirectory(string fileName, IDokanFileInfo info)
    {
        if (_writeProtected) return NtStatus.AccessDenied;
        lock (_sync)
        {
            var path = NormalizePath(fileName);
            if (IsRecyclePath(path)) return NtStatus.ObjectPathNotFound;
            if (!_nodes.TryGetValue(path, out var node) || !node.IsDirectory) return NtStatus.ObjectPathNotFound;
            return _nodes.Keys.Any(candidate => GetParent(candidate).Equals(path, StringComparison.OrdinalIgnoreCase))
                ? NtStatus.DirectoryNotEmpty : NtStatus.Success;
        }
    }

    public NtStatus MoveFile(string oldName, string newName, bool replace, IDokanFileInfo info)
    {
        if (_writeProtected) return NtStatus.AccessDenied;
        lock (_sync)
        {
            var oldPath = NormalizePath(oldName);
            var newPath = NormalizePath(newName);
            // Renaming is the only operation that stores a normalized path as a
            // key instead of just looking one up, so reject the unsafe-path
            // sentinel here as CreateFile and the journal restore already do.
            // The commit path validates entry paths again, but that invariant
            // lives in another file and must not be the only thing holding.
            if (newPath.Length == 0 || newPath.StartsWith('\0') || oldPath.StartsWith('\0'))
                return NtStatus.ObjectNameInvalid;
            // Renaming must not be a way to lift something out of the recycle
            // area, nor to push a live file into it behind the UI's back.
            if (IsRecyclePath(oldPath)) return NtStatus.ObjectNameNotFound;
            if (IsRecyclePath(newPath)) return NtStatus.AccessDenied;
            if (!_nodes.TryGetValue(oldPath, out var node)) return NtStatus.ObjectNameNotFound;
            if (oldPath.Equals(newPath, StringComparison.OrdinalIgnoreCase)) return NtStatus.Success;
            if (node.IsDirectory && newPath.StartsWith(oldPath + "/", StringComparison.OrdinalIgnoreCase))
                return NtStatus.ObjectNameInvalid;
            var newParent = GetParent(newPath);
            if (!_nodes.TryGetValue(newParent, out var parentNode) || !parentNode.IsDirectory)
                return NtStatus.ObjectPathNotFound;
            if (_nodes.TryGetValue(newPath, out var existing))
            {
                if (!replace) return NtStatus.ObjectNameCollision;
                if (existing.IsDirectory != node.IsDirectory) return NtStatus.AccessDenied;
                if (existing.IsDirectory && _nodes.Keys.Any(candidate =>
                        GetParent(candidate).Equals(newPath, StringComparison.OrdinalIgnoreCase)))
                    return NtStatus.DirectoryNotEmpty;
                ClearBlocks(existing);
                _nodes.Remove(newPath);
            }
            var affected = _nodes.Values.Where(item => item.Path.Equals(oldPath, StringComparison.OrdinalIgnoreCase)
                || item.Path.StartsWith(oldPath + "/", StringComparison.OrdinalIgnoreCase)).ToArray();
            foreach (var item in affected) _nodes.Remove(item.Path);
            foreach (var item in affected)
            {
                item.Path = newPath + item.Path[oldPath.Length..];
                _nodes[item.Path] = item;
            }
            RebuildChildren();
            MarkChanged();
            return NtStatus.Success;
        }
    }

    public NtStatus SetEndOfFile(string fileName, long length, IDokanFileInfo info)
    {
        if (_writeProtected) return NtStatus.AccessDenied;
        if (length < 0 || length > Capacity) return NtStatus.DiskFull;
        lock (_sync)
        {
            var requested = NormalizePath(fileName);
            if (IsRecyclePath(requested) || !_nodes.TryGetValue(requested, out var node) || node.IsDirectory)
                return NtStatus.ObjectNameNotFound;
            if (length > node.Length && UsedBytes() - node.Length + length > Capacity) return NtStatus.DiskFull;
            if (length < node.Length)
                TruncateNode(node, length);
            node.Length = length;
            node.LastWriteUtc = DateTime.UtcNow;
            MarkChanged();
            return NtStatus.Success;
        }
    }

    public NtStatus SetAllocationSize(string fileName, long length, IDokanFileInfo info)
    {
        if (_writeProtected) return NtStatus.AccessDenied;
        // Windows can reserve a larger allocation before or after changing
        // EOF.  Allocation must not alter the logical file length; treating
        // it as SetEndOfFile re-expanded files that had just been truncated.
        if (length < 0 || length > Capacity) return NtStatus.DiskFull;
        lock (_sync)
        {
            var requested = NormalizePath(fileName);
            return !IsRecyclePath(requested) && _nodes.TryGetValue(requested, out var node) && !node.IsDirectory
                ? NtStatus.Success
                : NtStatus.ObjectNameNotFound;
        }
    }
    public NtStatus LockFile(string fileName, long offset, long length, IDokanFileInfo info) => NtStatus.Success;
    public NtStatus UnlockFile(string fileName, long offset, long length, IDokanFileInfo info) => NtStatus.Success;

    public NtStatus GetDiskFreeSpace(out long freeBytesAvailable, out long totalNumberOfBytes,
        out long totalNumberOfFreeBytes, IDokanFileInfo info)
    {
        lock (_sync)
        {
            var used = _nodes.Values.Where(node => !node.IsDirectory).Sum(node => node.Length);
            totalNumberOfBytes = Capacity;
            freeBytesAvailable = totalNumberOfFreeBytes = Math.Max(0, Capacity - used);
            return NtStatus.Success;
        }
    }

    public NtStatus GetVolumeInformation(out string volumeLabel, out FileSystemFeatures features,
        out string fileSystemName, out uint maximumComponentLength, IDokanFileInfo info)
    {
        volumeLabel = SanitizeVolumeLabel(_opened.Vault.Name);
        fileSystemName = "PAVLT003";
        maximumComponentLength = 255;
        features = FileSystemFeatures.CasePreservedNames | FileSystemFeatures.UnicodeOnDisk;
        return NtStatus.Success;
    }

    public NtStatus GetFileSecurity(string fileName, out FileSystemSecurity security,
        AccessControlSections sections, IDokanFileInfo info)
    { security = null!; return NtStatus.NotImplemented; }
    public NtStatus SetFileSecurity(string fileName, FileSystemSecurity security,
        AccessControlSections sections, IDokanFileInfo info) => NtStatus.NotImplemented;
    public NtStatus Mounted(string mountPoint, IDokanFileInfo info) => NtStatus.Success;
    public NtStatus Unmounted(IDokanFileInfo info) => NtStatus.Success;
    public NtStatus FindStreams(string fileName, out IList<FileInformation> streams, IDokanFileInfo info)
    { streams = Array.Empty<FileInformation>(); return NtStatus.NotImplemented; }

    private NtStatus FindFilesCore(string fileName, string? pattern, out IList<FileInformation> files)
    {
        lock (_sync)
        {
            var path = NormalizePath(fileName);
            // The recycle area is ProtectedApp's own bookkeeping, not user
            // content: hide it from the mounted drive so it cannot be browsed,
            // renamed or deleted piecemeal by the application being used.
            // CreateFile already refuses a handle inside it, so this directory
            // is normally unreachable; answer as if it did not exist anyway
            // rather than let the listing be the one thing holding the line.
            if (IsRecyclePath(path))
            { files = Array.Empty<FileInformation>(); return NtStatus.ObjectPathNotFound; }
            if (!_nodes.TryGetValue(path, out var node) || !node.IsDirectory)
            { files = Array.Empty<FileInformation>(); return NtStatus.ObjectPathNotFound; }
            var children = _children.TryGetValue(path, out var existingChildren) ? existingChildren : [];
            if (path.Length == 0)
                children = children.Where(child => !IsRecyclePath(child.Path)).ToList();
            if (string.IsNullOrWhiteSpace(pattern))
            {
                if (!_unfilteredDirectoryEntries.TryGetValue(path, out var entries))
                {
                    entries = children.Select(ToInfo).ToArray();
                    _unfilteredDirectoryEntries[path] = entries;
                }
                files = entries;
                return NtStatus.Success;
            }

            files = children
                .Where(child => FileSystemName.MatchesWin32Expression(pattern, GetName(child.Path), true))
                .Select(ToInfo).ToArray();
            return NtStatus.Success;
        }
    }

    private void RemovePath(string path, bool directory)
    {
        if (!_nodes.TryGetValue(path, out var node) || node.IsDirectory != directory) return;
        if (directory && _nodes.Keys.Any(candidate => GetParent(candidate).Equals(path, StringComparison.OrdinalIgnoreCase))) return;
        if (TryRecycle(path, node))
        {
            RebuildChildren();
            MarkChanged();
            return;
        }
        ClearBlocks(node);
        _nodes.Remove(path);
        RebuildChildren();
        MarkChanged();
    }

    /// <summary>
    /// Moves a deleted entry into the vault's recycle area instead of dropping
    /// it, so a deletion inside a virtual drive stays recoverable until the
    /// user empties it.
    /// </summary>
    /// <remarks>
    /// The entry keeps its encrypted blocks and simply changes path, so this
    /// costs no re-encryption and the existing journal and commit paths carry
    /// it unchanged. Entries already inside the recycle area are deleted for
    /// real, which is what makes emptying it possible.
    /// </remarks>
    private bool TryRecycle(string path, Node node)
    {
        if (!RecycleEnabled || IsRecyclePath(path)) return false;
        // A directory is recycled only as a whole, and it is empty by the time
        // we get here, so its children never need rewriting.
        // The original path is encoded into the recycled name rather than kept
        // in a field: it has to survive the commit and the next unlock, and the
        // vault index stores only paths. '/' is not a legal path character here
        // (NormalizePath splits on it), so it is escaped.
        var stamp = DateTime.UtcNow.ToString("yyyyMMddHHmmssfff");
        var encodedOrigin = path.Replace(OriginSeparator, OriginSeparator + OriginSeparator)
            .Replace("/", OriginSeparator + "s");
        var target = $"{RecycleFolderName}/{stamp}{OriginSeparator}{encodedOrigin}";
        // Two deletions can land in the same millisecond, and deleting the same
        // name twice is ordinary (save, delete, recreate, delete). Falling back
        // to a real delete on a collision would silently lose the file, so
        // disambiguate instead.
        for (var attempt = 2; _nodes.ContainsKey(target) && attempt < 1_000; attempt++)
            target = $"{RecycleFolderName}/{stamp}-{attempt}{OriginSeparator}{encodedOrigin}";
        if (_nodes.ContainsKey(target)) return false;
        EnsureParents(target);
        _nodes.Remove(path);
        // Only the path changes; the node keeps its kind, blocks and timestamps.
        node.Path = target;
        _nodes[target] = node;
        return true;
    }

    /// <summary>Permanently removes everything in the recycle area.</summary>
    public int EmptyRecycleBin()
    {
        lock (_sync)
        {
            var removed = 0;
            var cleared = 0;
            foreach (var path in _nodes.Keys.Where(IsRecyclePath).ToArray())
            {
                if (!_nodes.TryGetValue(path, out var node)) continue;
                ClearBlocks(node);
                _nodes.Remove(path);
                cleared++;
                // Report what the user deleted, not the container folders that
                // held it: "2 entries" for one recycled file would be wrong.
                if (!node.IsDirectory) removed++;
            }
            if (cleared == 0) return 0;
            RebuildChildren();
            MarkChanged();
            return removed;
        }
    }

    /// <summary>How many recoverable entries the recycle area currently holds.</summary>
    public int CountRecycledEntries()
    {
        lock (_sync) return _nodes.Keys.Count(path => IsRecyclePath(path) && !_nodes[path].IsDirectory);
    }

    /// <summary>Everything currently recoverable, most recently deleted first.</summary>
    public IReadOnlyList<VaultRecycledEntry> ListRecycledEntries()
    {
        lock (_sync)
        {
            return _nodes
                .Where(pair => IsRecyclePath(pair.Key) && !pair.Value.IsDirectory
                    && !pair.Key.Equals(RecycleFolderName, StringComparison.OrdinalIgnoreCase))
                .Select(pair => new VaultRecycledEntry(pair.Key, DecodeOriginalPath(pair.Key),
                    pair.Value.Length, pair.Value.LastWriteUtc, DecodeDeletedUtc(pair.Key)))
                .OrderByDescending(entry => entry.DeletedUtc)
                .ThenBy(entry => entry.OriginalPath, StringComparer.OrdinalIgnoreCase)
                .ToArray();
        }
    }

    /// <summary>
    /// Moves one recycled entry back to where it was deleted from. Returns the
    /// path it was restored to, or null when it is gone or the original
    /// location is occupied again.
    /// </summary>
    public string? RestoreRecycledEntry(string id)
    {
        if (_writeProtected) return null;
        lock (_sync)
        {
            if (!IsRecyclePath(id) || !_nodes.TryGetValue(id, out var node) || node.IsDirectory) return null;
            var target = DecodeOriginalPath(id);
            if (target.Length == 0 || target.StartsWith('\0')) return null;
            // Never overwrite a file the user recreated after deleting this one.
            if (_nodes.ContainsKey(target)) return null;
            EnsureParents(target);
            _nodes.Remove(id);
            node.Path = target;
            _nodes[target] = node;
            RebuildChildren();
            MarkChanged();
            return target;
        }
    }

    /// <summary>Permanently discards one recycled entry. True when it was removed.</summary>
    public bool DiscardRecycledEntry(string id)
    {
        if (_writeProtected) return false;
        lock (_sync)
        {
            if (!IsRecyclePath(id) || !_nodes.TryGetValue(id, out var node) || node.IsDirectory) return false;
            ClearBlocks(node);
            _nodes.Remove(id);
            RebuildChildren();
            MarkChanged();
            return true;
        }
    }

    private static string DecodeOriginalPath(string recycledPath)
    {
        var name = GetName(recycledPath);
        var separator = name.IndexOf(OriginSeparator, StringComparison.Ordinal);
        if (separator < 0) return name;
        var encoded = name[(separator + OriginSeparator.Length)..];
        var result = new StringBuilder(encoded.Length);
        for (var index = 0; index < encoded.Length; index++)
        {
            if (encoded[index] != OriginSeparator[0] || index + 1 >= encoded.Length)
            {
                result.Append(encoded[index]);
                continue;
            }
            // An escape is either a literal separator or an encoded '/'.
            index++;
            result.Append(encoded[index] == 's' ? '/' : encoded[index]);
        }
        return NormalizePath(result.ToString());
    }

    private static DateTime DecodeDeletedUtc(string recycledPath)
    {
        var name = GetName(recycledPath);
        var stamp = name.Length >= 17 ? name[..17] : name;
        return DateTime.TryParseExact(stamp, "yyyyMMddHHmmssfff",
            CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal,
            out var parsed)
            ? parsed
            : DateTime.MinValue;
    }

    // Chosen because NormalizePath rejects ':' and splits on '/', so neither
    // can appear in a vault path and be confused with this marker.
    private const string OriginSeparator = "~";

    /// <summary>
    /// True for the recycle area itself or anything inside it. Internal so the
    /// read-only adapter applies the same definition rather than repeating it.
    /// </summary>
    internal static bool IsRecyclePath(string path) =>
        path.Equals(RecycleFolderName, StringComparison.OrdinalIgnoreCase)
        || path.StartsWith(RecycleFolderName + "/", StringComparison.OrdinalIgnoreCase);

    internal const string RecycleFolderName = ".ProtectedApp.Recycle";
    /// <summary>Set false for a mount that must delete outright, such as a repair pass.</summary>
    public bool RecycleEnabled { get; set; } = true;

    private void MarkChanged()
    {
        HasChanges = true;
        NeedsJournal = true;
        _changeVersion++;
        // Sizes and timestamps may have changed. Recreate the lazily cached
        // directory views only when Explorer asks for them again.
        _unfilteredDirectoryEntries.Clear();
    }

    internal VaultJournalSnapshot CreateJournalSnapshot()
    {
        lock (_sync)
        {
            return new VaultJournalSnapshot(_nodes.Values.Where(node => node.Path.Length > 0)
                .OrderBy(node => node.Path, StringComparer.OrdinalIgnoreCase)
                .Select(node => new VaultJournalNode(node.Path, node.IsDirectory, node.Length, node.CreationUtc,
                    node.LastWriteUtc, node.FromOriginal, node.SourcePath, node.OriginalReadableLength,
                    node.Blocks?.ToDictionary(item => item.Key, item => item.Value.ToArray())))
                .ToArray());
        }
    }

    internal long EstimateJournalPlaintextBytes()
    {
        lock (_sync)
        {
            return _nodes.Values.Where(node => node.Path.Length > 0).Sum(node =>
                256L + (node.Path.Length + (node.SourcePath?.Length ?? 0)) * 4L
                + (node.Blocks?.Count ?? 0) * (BlockSize + 48L));
        }
    }

    internal void ApplyJournalSnapshot(VaultJournalSnapshot snapshot)
    {
        ArgumentNullException.ThrowIfNull(snapshot);
        if (snapshot.Nodes.Count > 20_000) throw new InvalidDataException("El diario contiene demasiados elementos.");
        lock (_sync)
        {
            var restored = new Dictionary<string, Node>(StringComparer.OrdinalIgnoreCase)
            {
                [string.Empty] = new Node(string.Empty, true, 0, DateTime.UtcNow, DateTime.UtcNow, true,
                    string.Empty, 0)
            };
            long totalLength = 0;
            foreach (var item in snapshot.Nodes)
            {
                var path = NormalizePath(item.Path);
                if (path.Length == 0 || path.StartsWith('\0') || item.Length < 0 || item.Length > Capacity
                    || item.OriginalReadableLength < 0 || item.OriginalReadableLength > Capacity)
                    throw new InvalidDataException("El diario contiene una entrada no válida.");
                if (item.IsDirectory && (item.Length != 0 || item.Blocks is { Count: > 0 }))
                    throw new InvalidDataException("El diario contiene un directorio no válido.");
                var sourcePath = item.SourcePath;
                if (item.FromOriginal && !item.IsDirectory)
                {
                    if (string.IsNullOrWhiteSpace(sourcePath)
                        || !_opened.TryGetEntryIndex(sourcePath, out var sourceIndex)
                        || _opened.Index.Entries[sourceIndex].IsDirectory)
                    {
                        // A crash can occur after the new primary container is
                        // atomically installed but before its journal is
                        // deleted. Renamed entries then already use their new
                        // path in the primary; applying the journal again must
                        // remain idempotent.
                        sourcePath = path;
                        if (!_opened.TryGetEntryIndex(sourcePath, out sourceIndex)
                            || _opened.Index.Entries[sourceIndex].IsDirectory)
                            throw new InvalidDataException("El diario hace referencia a contenido base no válido.");
                    }
                    if (item.OriginalReadableLength > _opened.Index.Entries[sourceIndex].Length)
                        throw new InvalidDataException("El diario supera la longitud del contenido base.");
                }
                totalLength = checked(totalLength + item.Length);
                if (totalLength > Capacity) throw new InvalidDataException("El diario supera la capacidad de la bóveda.");
                Dictionary<long, byte[]>? blocks = null;
                if (item.Blocks is { Count: > 0 })
                {
                    blocks = new Dictionary<long, byte[]>();
                    foreach (var block in item.Blocks)
                    {
                        if (block.Key < 0 || block.Value.Length != BlockSize
                            || block.Key >= Capacity / BlockSize)
                            throw new InvalidDataException("El diario contiene un bloque no válido.");
                        blocks.Add(block.Key, block.Value.ToArray());
                    }
                }
                var node = new Node(path, item.IsDirectory, item.Length, item.CreationUtc, item.LastWriteUtc,
                    item.FromOriginal, sourcePath, item.OriginalReadableLength)
                { Blocks = blocks };
                if (!restored.TryAdd(path, node)) throw new InvalidDataException("El diario contiene rutas duplicadas.");
            }
            foreach (var node in restored.Values.Where(node => node.Path.Length > 0))
            {
                var parent = GetParent(node.Path);
                if (!restored.TryGetValue(parent, out var parentNode) || !parentNode.IsDirectory)
                    throw new InvalidDataException("El diario contiene una jerarquía no válida.");
            }
            foreach (var oldNode in _nodes.Values) ClearBlocks(oldNode);
            _nodes.Clear();
            foreach (var item in restored) _nodes.Add(item.Key, item.Value);
            RebuildChildren();
            HasChanges = true;
            NeedsJournal = false;
            _changeVersion++;
        }
    }

    private void ReportActivity()
    {
        try { _activityObserved?.Invoke(); }
        catch { /* Un aviso de actividad nunca debe interrumpir Dokany. */ }
    }

    private static string SanitizeVolumeLabel(string name)
    {
        var cleaned = new string(name.Where(character => !"\\/:*?\"<>|".Contains(character)).ToArray()).Trim();
        return string.IsNullOrWhiteSpace(cleaned) ? "ProtectedApp" : cleaned[..Math.Min(cleaned.Length, 32)];
    }

    private void EnsureParents(string path)
    {
        var parent = GetParent(path);
        while (parent.Length > 0)
        {
            if (!_nodes.ContainsKey(parent)) _nodes[parent] = new Node(parent, true, 0, DateTime.UtcNow,
                DateTime.UtcNow, true, parent, 0);
            parent = GetParent(parent);
        }
    }

    private void RebuildChildren()
    {
        _children.Clear();
        _unfilteredDirectoryEntries.Clear();
        foreach (var node in _nodes.Values.Where(node => node.Path.Length > 0)) AddChild(node);
        foreach (var children in _children.Values)
            children.Sort((left, right) => StringComparer.OrdinalIgnoreCase.Compare(GetName(left.Path), GetName(right.Path)));
    }

    private void AddChild(Node node)
    {
        var parent = GetParent(node.Path);
        if (!_children.TryGetValue(parent, out var children)) _children[parent] = children = [];
        children.Add(node);
    }

    private int ReadNodeRange(Node node, byte[] buffer, int bufferOffset, long offset, int count) =>
        ReadNodeRange(_opened, node.SourcePath, node.FromOriginal, node.OriginalReadableLength, node.Blocks,
            buffer, bufferOffset, offset, count);

    private static int ReadNodeRange(VaultFormatV3.OpenedVault opened, string? sourcePath, bool fromOriginal,
        long originalReadableLength, IReadOnlyDictionary<long, byte[]>? blocks, byte[] buffer, int bufferOffset,
        long offset, int count, bool cacheOriginalChunks = true)
    {
        var remaining = count;
        var position = offset;
        while (remaining > 0)
        {
            var blockIndex = position / BlockSize;
            var blockOffset = (int)(position % BlockSize);
            var take = Math.Min(remaining, BlockSize - blockOffset);
            if (blocks is not null && blocks.TryGetValue(blockIndex, out var block))
            {
                Buffer.BlockCopy(block, blockOffset, buffer, bufferOffset, take);
            }
            else if (fromOriginal && sourcePath is not null && position < originalReadableLength)
            {
                // Read all consecutive unmodified overlay blocks in one pass.
                // Previously every 64 KiB block created an intermediate range
                // array, even though Explorer had already supplied the final
                // destination buffer.
                var originalTake = GetContiguousOriginalLength(blocks, position,
                    (int)Math.Min(remaining, originalReadableLength - position));
                var read = VaultFormatV3.ReadFileRangeIntoAsync(opened, sourcePath, position,
                    buffer.AsMemory(bufferOffset, originalTake), cacheOriginalChunks).GetAwaiter().GetResult();
                if (read < originalTake) Array.Clear(buffer, bufferOffset + read, originalTake - read);
                take = originalTake;
            }
            else
            {
                Array.Clear(buffer, bufferOffset, take);
            }
            position += take;
            bufferOffset += take;
            remaining -= take;
        }
        return count;
    }

    private static int GetContiguousOriginalLength(IReadOnlyDictionary<long, byte[]>? blocks, long position,
        int maximumLength)
    {
        if (blocks is null || blocks.Count == 0) return maximumLength;
        var length = maximumLength;
        var end = position + maximumLength;
        var nextBlock = position / BlockSize + 1;
        while (nextBlock * (long)BlockSize < end)
        {
            if (blocks.ContainsKey(nextBlock))
            {
                length = checked((int)(nextBlock * (long)BlockSize - position));
                break;
            }
            nextBlock++;
        }
        return length;
    }

    private void WriteNodeRange(Node node, byte[] buffer, int bufferOffset, long offset, int count)
    {
        var remaining = count;
        var position = offset;
        while (remaining > 0)
        {
            var blockIndex = position / BlockSize;
            var blockOffset = (int)(position % BlockSize);
            var take = Math.Min(remaining, BlockSize - blockOffset);
            var block = GetWritableBlock(node, blockIndex);
            Buffer.BlockCopy(buffer, bufferOffset, block, blockOffset, take);
            position += take;
            bufferOffset += take;
            remaining -= take;
        }
    }

    private byte[] GetWritableBlock(Node node, long blockIndex)
    {
        node.Blocks ??= new Dictionary<long, byte[]>();
        if (node.Blocks.TryGetValue(blockIndex, out var existing)) return existing;
        var block = new byte[BlockSize];
        var offset = blockIndex * (long)BlockSize;
        if (node.FromOriginal && node.SourcePath is not null && offset < node.OriginalReadableLength)
        {
            var bytes = (int)Math.Min(BlockSize, node.OriginalReadableLength - offset);
            // Preserve the unchanged part of the original file directly in
            // the editable block.  A first small edit must not allocate a
            // second 64 KiB plaintext buffer just to copy it here.
            _ = VaultFormatV3.ReadFileRangeIntoAsync(_opened, node.SourcePath, offset,
                block.AsMemory(0, bytes)).GetAwaiter().GetResult();
        }
        node.Blocks[blockIndex] = block;
        return block;
    }

    private void TruncateNode(Node node, long length)
    {
        node.OriginalReadableLength = Math.Min(node.OriginalReadableLength, length);
        if (node.Blocks is null) return;
        var lastBlock = length / BlockSize;
        foreach (var blockIndex in node.Blocks.Keys.Where(index => index > lastBlock).ToArray())
        {
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(node.Blocks[blockIndex]);
            node.Blocks.Remove(blockIndex);
        }
        var tail = (int)(length % BlockSize);
        if (tail > 0)
        {
            var block = GetWritableBlock(node, lastBlock);
            Array.Clear(block, tail, BlockSize - tail);
        }
    }

    private static FileInformation ToInfo(Node node) => new()
    {
        FileName = GetName(node.Path),
        Attributes = node.IsDirectory ? FileAttributes.Directory : FileAttributes.Normal,
        CreationTime = node.CreationUtc,
        LastAccessTime = node.LastWriteUtc,
        LastWriteTime = node.LastWriteUtc,
        Length = node.IsDirectory ? 0 : node.Length
    };
    private static string NormalizePath(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || path is "\\" or "/") return string.Empty;
        var parts = path.Trim().Replace('\\', '/').Trim('/').Split('/', StringSplitOptions.RemoveEmptyEntries);
        if (parts.Any(part => part is "." or ".." || part.Contains(':'))) return "\0invalid";
        return string.Join('/', parts);
    }
    private long UsedBytes()
    {
        long total = 0;
        foreach (var node in _nodes.Values)
            if (!node.IsDirectory) total += node.Length;
        return total;
    }

    private static string GetParent(string path) { var i = path.LastIndexOf('/'); return i < 0 ? string.Empty : path[..i]; }
    private static string GetName(string path) { var i = path.LastIndexOf('/'); return i < 0 ? path : path[(i + 1)..]; }

    private static void ClearBlocks(Node node)
    {
        if (node.Blocks is null) return;
        foreach (var block in node.Blocks.Values)
            System.Security.Cryptography.CryptographicOperations.ZeroMemory(block);
        node.Blocks.Clear();
    }

    public void Dispose()
    {
        lock (_sync)
        {
            foreach (var node in _nodes.Values) ClearBlocks(node);
            _nodes.Clear();
            _children.Clear();
            _unfilteredDirectoryEntries.Clear();
        }
    }

    private sealed class Node(string path, bool isDirectory, long length, DateTime creationUtc,
        DateTime lastWriteUtc, bool fromOriginal, string? sourcePath, long originalReadableLength)
    {
        public string Path { get; set; } = path;
        public bool IsDirectory { get; } = isDirectory;
        public long Length { get; set; } = length;
        public DateTime CreationUtc { get; set; } = creationUtc;
        public DateTime LastWriteUtc { get; set; } = lastWriteUtc;
        public bool FromOriginal { get; set; } = fromOriginal;
        public string? SourcePath { get; } = sourcePath;
        public long OriginalReadableLength { get; set; } = originalReadableLength;
        public Dictionary<long, byte[]>? Blocks { get; set; }
    }

    private sealed class SnapshotNode(string path, bool isDirectory, long length, DateTime creationUtc,
        DateTime lastWriteUtc, bool fromOriginal, string? sourcePath, long originalReadableLength,
        IReadOnlyDictionary<long, byte[]>? blocks)
    {
        public string Path { get; } = path;
        public bool IsDirectory { get; } = isDirectory;
        public long Length { get; } = length;
        public DateTime CreationUtc { get; } = creationUtc;
        public DateTime LastWriteUtc { get; } = lastWriteUtc;
        public bool FromOriginal { get; } = fromOriginal;
        public string? SourcePath { get; } = sourcePath;
        public long OriginalReadableLength { get; } = originalReadableLength;
        public IReadOnlyDictionary<long, byte[]>? Blocks { get; } = blocks;

        public static SnapshotNode From(Node node, bool copyBlocks)
        {
            Dictionary<long, byte[]>? blocks = null;
            if (copyBlocks && node.Blocks is { Count: > 0 })
                blocks = node.Blocks.ToDictionary(item => item.Key, item => item.Value.ToArray());
            return new SnapshotNode(node.Path, node.IsDirectory, node.Length, node.CreationUtc,
                node.LastWriteUtc, node.FromOriginal, node.SourcePath, node.OriginalReadableLength,
                blocks ?? node.Blocks);
        }
    }

    private sealed class OverlayReadStream(VaultFormatV3.OpenedVault opened, SnapshotNode node) : Stream
    {
        private long _position;
        public override bool CanRead => true; public override bool CanSeek => true; public override bool CanWrite => false;
        public override long Length => node.Length;
        public override long Position { get => _position; set => _position = Math.Clamp(value, 0, node.Length); }
        public override int Read(byte[] buffer, int offset, int count)
        {
            var read = (int)Math.Min(count, node.Length - _position);
            if (read <= 0) return 0;
            ReadNodeRange(opened, node.SourcePath, node.FromOriginal, node.OriginalReadableLength, node.Blocks,
                buffer, offset, _position, read, cacheOriginalChunks: false);
            _position += read;
            return read;
        }
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (cancellationToken.IsCancellationRequested)
                return ValueTask.FromCanceled<int>(cancellationToken);
            // Vault consolidation supplies an array-backed buffer here. Read
            // straight into it instead of allocating another chunk-sized
            // temporary array for every encrypted block written to disk.
            if (System.Runtime.InteropServices.MemoryMarshal.TryGetArray(buffer, out ArraySegment<byte> segment)
                && segment.Array is not null)
            {
                return ValueTask.FromResult(Read(segment.Array, segment.Offset, segment.Count));
            }

            var temporary = new byte[buffer.Length];
            try
            {
                var read = Read(temporary, 0, temporary.Length);
                temporary.AsMemory(0, read).CopyTo(buffer);
                return ValueTask.FromResult(read);
            }
            finally { System.Security.Cryptography.CryptographicOperations.ZeroMemory(temporary); }
        }
        public override long Seek(long offset, SeekOrigin origin) { Position = origin switch { SeekOrigin.Begin => offset, SeekOrigin.Current => _position + offset, _ => node.Length + offset }; return _position; }
        public override void Flush() { }
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }
}

internal sealed record VaultJournalSnapshot(IReadOnlyList<VaultJournalNode> Nodes) : IDisposable
{
    public void Dispose()
    {
        foreach (var node in Nodes)
        {
            if (node.Blocks is null) continue;
            foreach (var block in node.Blocks.Values)
                System.Security.Cryptography.CryptographicOperations.ZeroMemory(block);
        }
    }
}
internal sealed record VaultJournalNode(string Path, bool IsDirectory, long Length, DateTime CreationUtc,
    DateTime LastWriteUtc, bool FromOriginal, string? SourcePath, long OriginalReadableLength,
    Dictionary<long, byte[]>? Blocks);
