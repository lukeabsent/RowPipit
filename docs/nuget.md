# RowPipit

Embedded indexed LINQ tables for immutable .NET 10 records. Choose in-memory storage or a local file with a write-ahead log (WAL) and automatic recovery.

```csharp
using RowPipit;

using var events = Table<Event, int>.Open("events.rp", e => e.Id,
    index => index.Hash(e => e.Name));

if (!events.TryGet(1, out _))
    events.Insert(new Event(1, "opened"));

var latest = events.Query().OrderByDescending(e => e.Id).Take(1);
Console.WriteLine(latest.Explain());
Console.WriteLine(latest.ToArrayWithStats().Rows[0].Name);

public sealed record Event(int Id, string Name);
```

For memory-only storage, use `new Table<Event, int>(e => e.Id)`. Use `Upsert` to replace immutable rows. Unsupported query shapes run through LINQ to Objects over a full snapshot.

Each successful file-backed mutation flushes its WAL record. Reopen the same path with the same model and indexes to restore the snapshot and replay the log. `Checkpoint()` compacts the file. Dispose the table to release its exclusive lease.

Experimental format. Keep backups. Use a private local directory, one open instance per file and stable records that round-trip through System.Text.Json. All rows and indexes must fit in RAM. Recovery covers process termination. The package provides no multi-operation transactions or power-loss guarantee.

To share a table across processes, use the matching `RowPipit.Server` ASP.NET Core package and `RowPipit.Client` SDK. Only the server opens the files.

MIT license.
