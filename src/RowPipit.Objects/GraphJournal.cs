using RowPipit.Engine.Storage;

namespace RowPipit.Objects;

// The store serializes calls. Each frame after the snapshot represents one
// entire graph commit, including all of its new, changed and deleted objects.
internal sealed class GraphJournal : IDisposable
{
    private sealed record Snapshot(int Format, string Schema, Guid Revision, int Count);
    private const int Format = 1;
    private enum State { Created, Ready, Faulted, Disposed }

    private readonly string _path;
    private readonly string _schema;
    private readonly FileStream _lease;
    private FileStream _stream;
    private Guid _revision;
    private State _state;

    internal int Pending { get; private set; }

    internal GraphJournal(string path, string schema)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentException.ThrowIfNullOrWhiteSpace(schema);
        _schema = schema;
        _path = Path.GetFullPath(path);
        if (Path.GetFileName(_path).Length == 0)
            throw new ArgumentException("A graph path must include a file name.", nameof(path));

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // An append would follow a symlink, while a checkpoint would replace it.
        if (new FileInfo(_path).LinkTarget is not null || new FileInfo(_path + ".lock").LinkTarget is not null)
            throw new IOException("Use a regular local graph file without symbolic links.");

        // The lease outlives each data stream, including the gap during replacement.
        _lease = JsonFrames.OpenExclusive(_path + ".lock", FileMode.OpenOrCreate);
        try
        {
            if (!File.Exists(_path))
                PublishSnapshot(Guid.Empty, [], initial: true);
            _stream = JsonFrames.OpenExclusive(_path, FileMode.Open);
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    internal Guid Recover(Action<StoredNode> loadSnapshotNode, Action<GraphBatch> replay)
    {
        ArgumentNullException.ThrowIfNull(loadSnapshotNode);
        ArgumentNullException.ThrowIfNull(replay);
        if (_state != State.Created)
            throw new InvalidOperationException("A graph journal can only be recovered once.");

        _state = State.Faulted;
        var snapshot = ReadSnapshotFrame<Snapshot>();
        if (snapshot.Format != Format || snapshot.Schema != _schema)
            throw new InvalidDataException("The graph format or schema differs from the requested model.");
        if (snapshot.Count < 0 || (snapshot.Revision == Guid.Empty && snapshot.Count != 0) ||
            snapshot.Count > (_stream.Length - _stream.Position) / (JsonFrames.HeaderSize + 1))
            throw new InvalidDataException("Invalid or incomplete graph snapshot.");

        for (int i = 0; i < snapshot.Count; i++)
            loadSnapshotNode(ReadSnapshotFrame<StoredNode>());
        _revision = snapshot.Revision;

        while (_stream.Position < _stream.Length)
        {
            long start = _stream.Position;
            byte[] payload;
            try
            {
                payload = JsonFrames.Read(_stream);
            }
            catch (EndOfStreamException)
            {
                // Only a torn final append is repairable. Never truncate on a
                // checksum, decoding, revision or application failure.
                _stream.SetLength(start);
                _stream.Position = start;
                _stream.Flush(flushToDisk: true);
                break;
            }

            var batch = JsonFrames.Decode<GraphBatch>(payload);
            ValidateBatch(batch);
            replay(batch);
            _revision = batch.Revision;
            Pending = checked(Pending + 1);
        }

        _state = State.Ready;
        return _revision;
    }

    private T ReadSnapshotFrame<T>() where T : class
    {
        try { return JsonFrames.Decode<T>(JsonFrames.Read(_stream)); }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("Incomplete graph snapshot.", e);
        }
    }

    private void ValidateBatch(GraphBatch batch)
    {
        if (batch.Previous != _revision || batch.Revision == Guid.Empty || batch.Revision == _revision)
            throw new InvalidDataException("Broken graph journal revision chain.");
        if (batch.Puts is null || batch.Deletes is null ||
            (batch.Puts.Length == 0 && batch.Deletes.Length == 0) ||
            batch.Puts.Any(static node => node is null))
            throw new InvalidDataException("Invalid graph commit.");
    }

    internal void Append(GraphBatch batch)
    {
        EnsureHealthy();
        ArgumentNullException.ThrowIfNull(batch);
        ValidateBatch(batch);
        int pending = checked(Pending + 1);
        var payload = JsonFrames.Encode(batch);

        // Serialization and size checks leave the file untouched. An I/O failure
        // after this point has an uncertain outcome until the next recovery.
        _state = State.Faulted;
        JsonFrames.Write(_stream, payload);
        _stream.Flush(flushToDisk: true);
        _revision = batch.Revision;
        Pending = pending;
        _state = State.Ready;
    }

    internal void Checkpoint(Guid revision, IReadOnlyCollection<StoredNode> nodes)
    {
        EnsureHealthy();
        ArgumentNullException.ThrowIfNull(nodes);
        if (revision != _revision || (revision == Guid.Empty && nodes.Count != 0))
            throw new InvalidOperationException("Cannot checkpoint a different graph revision.");

        PublishSnapshot(revision, nodes, initial: false);
        _stream = JsonFrames.OpenExclusive(_path, FileMode.Open);
        _stream.Position = _stream.Length;
        Pending = 0;
        _state = State.Ready;
    }

    private void PublishSnapshot(Guid revision, IReadOnlyCollection<StoredNode> nodes, bool initial)
    {
        string temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        var staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (staged)
            {
                var snapshot = new Snapshot(Format, _schema, revision, nodes.Count);
                JsonFrames.Write(staged, JsonFrames.Encode(snapshot));
                int count = 0;
                foreach (var node in nodes)
                {
                    ArgumentNullException.ThrowIfNull(node);
                    JsonFrames.Write(staged, JsonFrames.Encode(node));
                    count++;
                }
                if (count != snapshot.Count)
                    throw new InvalidOperationException("The graph changed during its checkpoint.");
                staged.Flush(flushToDisk: true);
            }

            // A failed staging operation leaves the old log usable. From here
            // until the new stream is open, any failure requires a fresh open.
            if (!initial)
            {
                _state = State.Faulted;
                _stream.Dispose();
            }
            File.Move(temporary, _path, overwrite: !initial);
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    internal void EnsureHealthy()
    {
        ObjectDisposedException.ThrowIf(_state == State.Disposed, this);
        if (_state != State.Ready)
            throw new InvalidOperationException("The graph journal is unavailable. Dispose and reopen the store.");
    }

    public void Dispose()
    {
        if (_state == State.Disposed) return;
        _state = State.Disposed;
        try { _stream.Dispose(); }
        finally { _lease.Dispose(); }
    }
}
