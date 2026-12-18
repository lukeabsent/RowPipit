# Query behavior

A `Table<TRow, TKey>` holds one current record per primary key. `Query()` returns an `IQueryable<TRow>`. It is deferred. Enumerating it again observes a new read of the table and rebinds captured filter values.

## Read the plan

```csharp
var recent = orders.Query().Where(x => x.Id > 80_000)
    .OrderByDescending(x => x.Id).Take(3);

var plan = recent.Explain();
foreach (var step in plan.Steps)
    Console.WriteLine(step);

var page = recent.ToArrayWithStats();
```

`Explain()` selects a plan without fetching records. `ToArrayWithStats()` executes once. Use `page.Plan` for the plan used during that execution, since a captured value may have changed.

| Property | Meaning |
|---|---|
| `Plan.Index` | Indexed property name, or null if no index was selected |
| `Plan.UsesFallback` | The provider delegates the expression to LINQ to Objects |
| `Candidates` | Handles selected before paging, or rows copied into the input snapshots for fallback |
| `Materialized` | Records retrieved from storage, including any needed for sorting or fallback |
| `Rows` | The resulting typed array, including any projection |

## What can run on indexes

The optimized path recognizes the following sequence. Steps are optional. An expression outside this shape can still run through the snapshot path.

1. One `Where` with a direct mapped property on the left and a literal or captured scalar on the right. Equality can use the primary key or a secondary index. A lower bound, upper bound or both on the same property can use an ordered index.
2. One ascending or descending ordering by the primary key. With a secondary filter, ordering may require loading and sorting all candidates.
3. `Skip` followed by `Take`, with integer arguments.
4. A direct property or field projection, or an argumentless `Count`, `LongCount` or `Any`. Other aggregates use LINQ to Objects.

Use `OrderBy` when the order matters. Without it, scans return storage order and deleted slots can be reused. String identity uses ordinal semantics. String sorting uses LINQ to Objects so the caller's comparer and culture apply.

## Writing and reading

```csharp
if (orders.TryGet(7, out var current))
    orders.Upsert(current with { CustomerId = 42 });

bool removed = orders.Delete(8);
```

- `Insert` fails on an existing key. `Upsert` replaces or inserts by primary key. Duplicate primary or unique secondary values raise an `InvalidOperationException`. A rejected uniqueness check leaves rows and indexes unchanged.
- Choose one index per public property. The primary key is already indexed. Supported types are `int`, `long`, `decimal`, `string`, `Guid`, `DateTime`, `DateTimeOffset`, `DateOnly` and `TimeOnly`. Indexed values must be non-null. Use stable auto-properties.
- RowPipit stores references. Treat the entire record graph as immutable. Reads, snapshots and projections do not deep-copy those objects.
- Each write and each optimized read is serialized per table. Fallback captures each table separately, then evaluates the query outside the locks. A multi-table query has no common snapshot across tables. Several calls, including a read followed by a write, do not form a transaction.
- Each ordered index adds memory overhead and may shift entries on writes. A hash lookup can return many handles for a common value. A fallback query copies row references for the full input before filtering. The current implementation is intended for data that comfortably fits in RAM.

## Persistent tables

`Table<TRow, TKey>.Open(...)` uses the same provider and indexes. Reopening restores rows from disk before any query runs. A fallback query takes a temporary in-memory copy of references. A disk checkpoint writes a durable copy of live data and compacts the WAL. See [persistence and recovery](persistence.md).

## Extending the provider

[SafeQuery](../src/RowPipit/Engine/Querying/SafeQuery.cs) recognizes the complete expression. The [planner](../src/RowPipit/Engine/Querying/HeuristicQueryPlanner.cs) chooses an access path. The [resolver](../src/RowPipit/Engine/Querying/EngineAccessPathResolver.cs) gets handles and the [executor](../src/RowPipit/Engine/Querying/SystemExpressionQueryExecutor.cs) applies the remaining operations. [TableQuery](../src/RowPipit/TableQuery.cs) captures a separate snapshot per source when the optimized path cannot handle the query.

Test each new optimization against LINQ to Objects. Include duplicate values, changed captured variables, empty inputs and different operator orders.
