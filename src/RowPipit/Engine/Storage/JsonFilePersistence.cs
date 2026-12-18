using System.Security.Cryptography;
using System.Text.Json;
using RowPipit.Engine.Abstractions;

namespace RowPipit.Engine.Storage;

internal enum MutationKind { Insert, Upsert, Delete }

internal interface IWriteAheadLog<T>
{
    void Append(MutationKind kind, object[] keys, T? row);
}

// One generation contains a snapshot followed by its WAL. Replacing that
// generation publishes a checkpoint and trims exactly the covered entries.
internal sealed class JsonFilePersistence<TRow, TKey> : IWriteAheadLog<TRow>, IDisposable
    where TRow : class where TKey : notnull
{
    private sealed record Snapshot(string Schema, long Sequence, int Count, int[] FreeSlots);
    private sealed record Entry(long Sequence, MutationKind Kind, TKey Key, TRow? Row);

    private readonly string _path;
    private readonly string _schema;
    private readonly int _interval;
    private readonly InMemoryEngineCollection<TRow> _rows;
    private readonly FileStream _lease;
    private FileStream _stream;
    private long _sequence;
    private long _checkpoint;
    private bool _uncertain;

    internal RecoveryInfo Recovery { get; }

    internal JsonFilePersistence(string path, InMemoryEngineCollection<TRow> rows, int checkpointInterval)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        ArgumentOutOfRangeException.ThrowIfNegative(checkpointInterval);
        _path = Path.GetFullPath(path);
        _rows = rows;
        _schema = SchemaId(rows.Schema);
        _interval = checkpointInterval;

        if (Path.GetFileName(_path).Length == 0)
            throw new ArgumentException("A table path must include a file name.", nameof(path));
        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        // An append would follow a link, while an atomic checkpoint would
        // replace the link itself and split the table into two histories.
        if (new FileInfo(_path).LinkTarget is not null || new FileInfo(_path + ".lock").LinkTarget is not null)
            throw new IOException("Use a regular local table file without symbolic links.");
        // A separate lease spans replacement of the data file. Never unlink
        // the lock file on close, which could race a second opener on Unix.
        _lease = JsonFrames.OpenExclusive(_path + ".lock", FileMode.OpenOrCreate);
        try
        {
            if (!File.Exists(_path))
                SaveSnapshot(initial: true);
            _stream = OpenDataFile();
            try
            {
                Recovery = Recover();
                rows.Log = this;
            }
            catch
            {
                _stream.Dispose();
                throw;
            }
        }
        catch
        {
            _lease.Dispose();
            throw;
        }
    }

    private static string SchemaId(EngineCollectionSchema schema)
    {
        // Resolve types from the caller's model only. A file never selects
        // a CLR type for activation.
        var type = typeof(TRow);
        JsonFrames.Options.MakeReadOnly(populateMissingResolver: true);
        var members = JsonFrames.Options.GetTypeInfo(type).Properties.Where(p => p.Get is not null).ToArray();
        if (type.IsAbstract || type == typeof(object) || members.Any(p => p.PropertyType == typeof(object)))
            throw new NotSupportedException("Persistent rows require concrete types and typed JSON properties.");
        var shape = new
        {
            Row = type.FullName,
            Key = typeof(TKey).FullName,
            schema.KeyMemberName,
            Members = members.OrderBy(p => p.Name, StringComparer.Ordinal)
                .Select(p => new { p.Name, Type = p.PropertyType.FullName }),
            Indexes = schema.Indexes.OrderBy(i => i.Name, StringComparer.Ordinal)
                .Select(i => new { i.Name, i.Kind, i.IsUnique })
        };
        return Convert.ToHexString(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(shape)));
    }

    private FileStream OpenDataFile()
        => JsonFrames.OpenExclusive(_path, FileMode.Open);

    private RecoveryInfo Recover()
    {
        try
        {
            RestoreSnapshot();
        }
        catch (EndOfStreamException e)
        {
            throw new InvalidDataException("Incomplete RowPipit snapshot.", e);
        }

        long truncated = 0;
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
                // Repair before accepting writes, otherwise the next acknowledged
                // append could become part of the incomplete record.
                truncated = _stream.Length - start;
                _stream.SetLength(start);
                _stream.Position = start;
                _stream.Flush(flushToDisk: true);
                break;
            }

            var entry = JsonFrames.Decode<Entry>(payload);
            if (entry.Sequence != checked(_sequence + 1))
                throw new InvalidDataException($"Unexpected WAL sequence at offset {start}.");

            Apply(entry);
            _sequence = entry.Sequence;
        }
        return new RecoveryInfo(_checkpoint, _sequence - _checkpoint, truncated);
    }

    private void RestoreSnapshot()
    {
        var header = JsonFrames.Decode<Snapshot>(JsonFrames.Read(_stream));
        if (header.Schema != _schema)
            throw new InvalidDataException("The row schema, primary key or indexes differ from the existing table.");
        if (header.FreeSlots is null || header.Count < 0 ||
            header.Sequence < (long)header.Count + header.FreeSlots.Length ||
            header.Count > (_stream.Length - _stream.Position) / JsonFrames.HeaderSize)
            throw new InvalidDataException("Invalid or incomplete snapshot header.");

        _sequence = _checkpoint = header.Sequence;
        _rows.PrepareSnapshotSlots(header.Count, header.FreeSlots);
        for (int i = 0; i < header.Count; i++)
        {
            var entry = JsonFrames.Decode<Entry>(JsonFrames.Read(_stream));
            if (entry.Kind != MutationKind.Insert || entry.Sequence != _checkpoint)
                throw new InvalidDataException("Unexpected snapshot row.");
            Apply(entry);
        }
    }

    private void Apply(Entry entry)
    {
        if (entry.Key is null) throw new InvalidDataException("Missing persisted primary key.");
        switch (entry.Kind)
        {
            case MutationKind.Insert when entry.Row is not null:
                _rows.InsertAsync(entry.Row).GetAwaiter().GetResult();
                break;
            case MutationKind.Upsert when entry.Row is not null:
                _rows.UpsertAsync(entry.Row).GetAwaiter().GetResult();
                break;
            case MutationKind.Delete when entry.Row is null:
                if (!_rows.DeleteAsync(entry.Key).GetAwaiter().GetResult())
                    throw new InvalidDataException("WAL delete references a missing row.");
                return;
            default:
                throw new InvalidDataException("Invalid persisted mutation.");
        }
        if (!_rows.TryGet(entry.Key, out var actual) || !ReferenceEquals(actual, entry.Row))
            throw new InvalidDataException("Persisted row and primary key disagree.");
    }

    private byte[] SerializeEntry(long sequence, MutationKind kind, object[] keys, TRow? row)
    {
        if (row is not null && row.GetType() != typeof(TRow))
            throw new ArgumentException("Persistent tables require the declared concrete row type.");
        var entry = new Entry(sequence, kind, (TKey)keys[0], row);
        var payload = JsonFrames.Encode(entry);

        // Don't acknowledge a row the configured JSON contract cannot restore.
        var copy = JsonFrames.Decode<Entry>(payload);
        if (!Equals(copy.Key, entry.Key) || (row is null) != (copy.Row is null) ||
            !payload.AsSpan().SequenceEqual(JsonFrames.Encode(copy)))
            throw new InvalidOperationException("The row must round-trip through System.Text.Json.");
        if (copy.Row is not null)
            _rows.ValidatePersistedKeys(copy.Row, keys);
        return payload;
    }

    // The collection calls this after constraint checks and before touching
    // live rows. The caller holds the table lock until MarkApplied.
    public void Append(MutationKind kind, object[] keys, TRow? row)
    {
        long next = checked(_sequence + 1);
        var payload = SerializeEntry(next, kind, keys, row);
        if (_interval > 0 && _sequence - _checkpoint >= _interval)
            Checkpoint();

        _uncertain = true;
        JsonFrames.Write(_stream, payload);
        _stream.Flush(flushToDisk: true);
        _sequence = next;
    }

    internal void MarkApplied() => _uncertain = false;

    internal void EnsureHealthy()
    {
        if (_uncertain)
            throw new InvalidOperationException("A disk operation did not complete. Dispose and reopen the table.");
    }

    internal void Checkpoint() => SaveSnapshot(initial: false);

    private void SaveSnapshot(bool initial)
    {
        string temporary = $"{_path}.{Guid.NewGuid():N}.tmp";
        var staged = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None);
        try
        {
            using (staged)
            {
                var snapshot = new Snapshot(_schema, _sequence, _rows.Count, _rows.ExportFreeSlots());
                JsonFrames.Write(staged, JsonFrames.Encode(snapshot));
                foreach (var (value, keys) in _rows.ExportRows())
                    JsonFrames.Write(staged, SerializeEntry(_sequence, MutationKind.Insert, keys, value));
                staged.Flush(flushToDisk: true);
            }

            if (!initial)
            {
                _uncertain = true;
                _stream.Dispose();
            }
            File.Move(temporary, _path, overwrite: !initial);
            if (!initial)
            {
                _stream = OpenDataFile();
                _stream.Position = _stream.Length;
                _checkpoint = _sequence;
                _uncertain = false;
            }
        }
        catch
        {
            try { File.Delete(temporary); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
            throw;
        }
    }

    public void Dispose()
    {
        try { _stream.Dispose(); }
        finally { _lease.Dispose(); }
    }
}
