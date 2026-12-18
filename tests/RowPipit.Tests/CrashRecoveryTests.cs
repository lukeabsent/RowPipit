using System.Diagnostics;
using RowPipit.CrashWriter;

namespace RowPipit.Tests;

public sealed class CrashRecoveryTests
{
    [Theory]
    [InlineData(CrashPoint.WalOnly)]
    [InlineData(CrashPoint.CheckpointThenWal)]
    [InlineData(CrashPoint.DuringCheckpoint)]
    public async Task Abrupt_process_exit_preserves_acknowledged_writes_and_allows_new_writes(CrashPoint point)
    {
        var directory = Directory.CreateTempSubdirectory("RowPipit-crash-");
        try
        {
            var path = Path.Combine(directory.FullName, "trades.rp");
            await KillWriterAsync(path, point);

            using (var recovered = Trade.Open(path))
            {
                Assert.Equal(3, recovered.Count);
                Assert.False(recovered.TryGet(2, out _));
                Assert.True(recovered.TryGet(1, out var updated));
                Assert.Equal(new Trade(1, "X", 50) { Memo = new string('x', 16384) }, updated);
                Assert.True(recovered.TryGet(3, out var unchanged));
                Assert.Equal(new Trade(3, "C", 30), unchanged);

                var bySymbol = recovered.Query().Where(x => x.Symbol == "B").ToArrayWithStats();
                Assert.Equal(nameof(Trade.Symbol), bySymbol.Plan.Index);
                Assert.Equal(new Trade(4, "B", 40), Assert.Single(bySymbol.Rows));
                var byPrice = recovered.Query().Where(x => x.Price >= 40).ToArrayWithStats();
                Assert.Equal(nameof(Trade.Price), byPrice.Plan.Index);
                Assert.Equal([1, 4], byPrice.Rows.Select(x => x.Id).Order().ToArray());

                Assert.ThrowsAny<InvalidOperationException>(() => recovered.Insert(new(5, "X", 60)));
                recovered.Insert(new(5, "A", 60));
            }

            using var reopened = Trade.Open(path);
            Assert.Equal(4, reopened.Count);
            Assert.True(reopened.TryGet(5, out var appended));
            Assert.Equal(new Trade(5, "A", 60), appended);
        }
        finally
        {
            // Windows can briefly retain file handles after forced termination.
            for (int attempt = 0; ; attempt++)
            {
                try { directory.Delete(recursive: true); break; }
                catch (IOException) when (attempt < 20) { await Task.Delay(50); }
            }
        }
    }

    private static async Task KillWriterAsync(string path, CrashPoint point)
    {
        var start = new ProcessStartInfo("dotnet")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            ArgumentList = { typeof(Trade).Assembly.Location, path, point.ToString() }
        };
        using var writer = Process.Start(start) ?? throw new InvalidOperationException("Cannot start crash writer.");
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(30));
        var errors = writer.StandardError.ReadToEndAsync(timeout.Token);
        try
        {
            var signal = await writer.StandardOutput.ReadLineAsync(timeout.Token);
            if (signal is null)
                Assert.Fail($"Crash writer exited before the barrier. {await errors}");
            Assert.Equal(point == CrashPoint.DuringCheckpoint ? "writing checkpoint" : "writes acknowledged", signal);
            Assert.ThrowsAny<IOException>(() => { using var competingWriter = Trade.Open(path); });
            Assert.False(writer.HasExited);
        }
        finally
        {
            if (!writer.HasExited)
                writer.Kill();
            await writer.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(10));
            await ProcessExit.WaitForFilesAsync(path);
        }
    }
}
