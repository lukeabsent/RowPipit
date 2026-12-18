# Contributing to RowPipit

For an incorrect result, please include a small set of immutable records, the index definitions, the LINQ query, the expected result and the result you observed. A matching LINQ to Objects example is especially helpful. Use synthetic data.

## Local checks

With the .NET 10 SDK, run these commands from the repository root.

```sh
dotnet restore RowPipit.slnx
dotnet build RowPipit.slnx -c Release --no-restore -warnaserror
dotnet test RowPipit.slnx -c Release --no-build
dotnet run -c Release --no-build --project samples/Orders
dotnet run -c Release --no-build --project samples/DurableOrders
dotnet run -c Release --no-build --project samples/DurableOrders
dotnet pack src/RowPipit -c Release --no-build -o artifacts
dotnet pack src/RowPipit.Client -c Release --no-build -o artifacts
dotnet pack src/RowPipit.Server -c Release --no-build -o artifacts
dotnet pack src/RowPipit.Objects -c Release --no-build -o artifacts
dotnet pack src/RowPipit.Objects.Client -c Release --no-build -o artifacts
dotnet publish src/RowPipit.Host -c Release --no-build -o artifacts/host
```

The durable sample reuses `orders.rp` in the current directory. Use a fresh working directory or pass a dedicated demo path after `--`. The crash tests run isolated child processes and terminate only those children. When changing the file format, test truncated frames, invalid checksums, failed appends, checkpoint interruption and a subsequent successful restart.

Network tests use real loopback ports. The standalone test opens 100 independent clients, checks a competing update, terminates its own child server and verifies the recovered data. See the [network guide](docs/network.md) for a manual demo. Never include API keys or real customer data in reports.

For graph changes, exercise the same transaction in memory, after reopening a file and over a real HTTP connection. Verify reference identity, cycles, concurrent versions, rollback and all-or-nothing recovery. See the [object guide](docs/objects.md).

For query changes, add a test that compares results to LINQ to Objects and checks the chosen path. For storage changes, check the state of all affected indexes after both successful and rejected writes. Include the .NET version, data distribution, query, warmup and measurement method with performance claims.

Keep changes focused. By submitting a contribution, you confirm that you have the right to contribute it under the [MIT license](LICENSE).
