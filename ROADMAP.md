# RowPipit roadmap

RowPipit aims to make it easy to store and query linked .NET objects in an application or behind a shared server. The priorities below are proposals. Feedback and reproducible workloads will guide their order.

## Available in the first alpha

- [Indexed tables](docs/queries.md) support LINQ queries, query plans and execution statistics.
- [File-backed storage](docs/persistence.md) supports checkpoints, write-ahead logging and recovery after a process crash.
- [Object databases](docs/objects.md) preserve shared references and cycles. A transaction can atomically change multiple types in one object database.
- [Client and server](docs/network.md) support multiple applications sharing one host.

The object API currently loads the reachable graph when you read a root. The indexed LINQ provider operates on tables. Bringing these capabilities together is the next priority.

## Next · Query through relationships

Find a customer's orders without fetching every order and customer first. Start with a single reference and a scalar comparison, such as the following proposed LINQ predicate.

```csharp
order => order.Customer != null && order.Customer.Name == "Ada"
```

- Define how missing references, sorting and paging behave. Compare embedded and remote results with LINQ to Objects.
- Let applications declare indexes for common relationship queries. Keep results correct when a customer is renamed, an order changes customer, a transaction rolls back or the database reopens.
- Show the chosen index and the number of objects read so callers can verify the cost of a query.

## Then · Control how much data loads

- Let callers request selected relationships and page large collections. Make additional network requests explicit.
- Preserve a single instance per object ID within a transaction, including when two pages reach the same object.
- Verify that saving a partially loaded object cannot erase links the caller never fetched.

## Before a stable release

- **Data compatibility.** Document supported file and protocol versions. Test opening older data, migrating a model and restoring a backup after an interrupted upgrade.
- **Recovery and concurrency.** Extend crash and conflict tests to sustained mixed workloads. Publish reproducible measurements of latency, memory use and recovery time.
- **Server access.** Support separate client credentials and read-only access. Test permission checks for linked objects, writes and checkpoints.

## Help set priorities

Share a small model, the query or transaction you need, the approximate number of records and whether you run embedded or over HTTP. Use synthetic data. The [contributing guide](CONTRIBUTING.md) describes how to reproduce an issue locally.
