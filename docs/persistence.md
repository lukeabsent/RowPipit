# Persistence and recovery

A file-backed table keeps the same rows and indexes in RAM as an in-memory table. The file lets the application rebuild that state after a restart. Each file holds one table. See the [runnable example](../samples/DurableOrders/Program.cs).

## Open and close

```csharp
using var orders = Table<Order, int>.Open("data/orders.rp", x => x.Id,
    indexes => indexes.Hash(x => x.CustomerId).Ordered(x => x.Total),
    checkpointInterval: 10_000);
```

The first open creates the directory and file if necessary. Use the same model, primary key and index definitions on subsequent opens. Check the path carefully. A different path can create a new, empty table. A pre-existing empty or invalid file fails to open.

Use a dedicated private directory on a local filesystem that supports exclusive file access and atomic same-directory replacement. Avoid hard links, symbolic links, aliases, network shares and cloud-synced folders. The data is unencrypted. Set permissions at the directory level since a checkpoint creates a replacement file.

| File | Purpose |
|---|---|
| `orders.rp` | Current snapshot followed by the WAL. Both are needed for the latest state. |
| `orders.rp.lock` | The exclusive file handle prevents other RowPipit instances from opening this table. The file can remain after a normal shutdown. |
| `orders.rp.<random>.tmp` | Staging file for a checkpoint. A killed process can leave one behind. Recovery ignores it. |

Keep the table in a `using` scope. Dispose releases the lease. Access through the table or a deferred query after disposal throws. Copy the data file for backup only while the table is closed and there is no writer. Never delete the lock file to take over an active writer.

## Write path

1. Under the table lock, evaluate the primary and indexed keys and check uniqueness. Rejected writes and deletes of absent keys leave the WAL untouched.
2. Encode a typed insert, upsert or delete with the next sequence number. Validate serialization before writing. If an automatic checkpoint is due, complete it first.
3. Append the checksummed frame and call `FileStream.Flush(flushToDisk: true)`.
4. Update the live rows and indexes, then return to the caller.

A successful return requires no additional save call. A crash between the flush and the return can leave a write on disk that the caller did not see acknowledged. Check the primary key and stored value before retrying an uncertain operation. A failed append or uncertain file replacement blocks further access on that instance. Dispose it and reopen. A single operation is the unit of recovery. Multiple operations or tables cannot commit as a group.

## Checkpoints

The default interval is 10,000 successful mutations since the last checkpoint. The next valid mutation first compacts the file. Set `checkpointInterval: 0` for manual checkpoints only. Call `orders.Checkpoint()` after a batch or during idle time. A memory-only table cannot be checkpointed.

A checkpoint writes a new snapshot, including the last sequence and free-slot map, flushes it to disk, then replaces the old file in one same-directory move. The old WAL remains intact until the snapshot is published. The table lock covers the entire operation. Allow enough time and free space for a second copy of the live rows. A longer interval reduces rewrite frequency and increases replay time. The log can grow indefinitely with automatic checkpoints disabled.

## Recovery after a process crash

Open the table normally. RowPipit validates the snapshot, restores its rows, and replays the subsequent WAL in sequence through the ordinary index and constraint code. Inspect `orders.Recovery` after open.

| Property | Meaning |
|---|---|
| `CheckpointSequence` | Sequence number stored in the snapshot, initially zero |
| `ReplayedWrites` | Complete WAL operations applied after that snapshot |
| `TruncatedBytes` | Bytes removed from an incomplete final WAL frame before admitting new writes |

An incomplete snapshot, invalid frame magic or length, checksum failure, sequence gap, duplicate sequence or mismatched schema stops recovery. Preserve the file and restore a known-good backup or investigate a copy. Checksums detect damaged contents. They cannot detect removal of an entire valid suffix, distinguish every truncation from a torn write, or authenticate a file. Only open trusted data.

The tests forcibly terminate a writer after an acknowledged append, after a checkpoint followed by additional writes, and during construction of a replacement snapshot. They also truncate the final frame at every byte boundary and verify another write survives the following restart. This is process-crash protection. Storage controllers, filesystem metadata durability and power loss are outside the tested guarantee.

## Format and model contract

The experimental v1 format uses frames with the magic bytes `RPF1`, a little-endian 32-bit payload length and its bitwise complement, a SHA-256 checksum of the payload and UTF-8 JSON. Each frame has a 64 MiB payload limit, including the header frame and its free-slot list. The first frame identifies the schema, snapshot sequence and row count. Snapshot rows follow, then one frame per WAL operation.

Use immutable, concrete records with deterministic public getters and constructors. Each write must round-trip through System.Text.Json with public fields enabled. Top-level `object` properties are rejected. Do not rely on runtime polymorphism, reference identity, ignored members, callbacks or private state. Do not mutate a stored record or access the same table from a getter. The engine stores references and serializes live records again at checkpoint time.

The schema check covers the declared row type name, top-level serialized member names and types, primary key and index definitions. It cannot verify nested type changes, constructor behavior or custom converter semantics. There is no automatic schema migration or compatibility promise across alpha formats. For model changes, read with the old model, transform the rows, write a separate file and verify it before retiring the original.
