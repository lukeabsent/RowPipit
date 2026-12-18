namespace RowPipit.CrashWriter;

public enum CrashPoint { WalOnly, CheckpointThenWal, DuringCheckpoint }

public sealed record Trade(int Id, string Symbol, int Price)
{
    internal static bool PauseOnSnapshot { get; set; }

    // Pause inside serialization, after at least one other live row was written.
    public string Memo
    {
        get
        {
            if (PauseOnSnapshot && Id == 4)
                Program.Pause("writing checkpoint");
            return field;
        }
        init;
    } = "";

    public static Table<Trade, int> Open(string path) =>
        Table<Trade, int>.Open(path, x => x.Id, i => i.Hash(x => x.Symbol, unique: true).Ordered(x => x.Price));
}

internal static class Program
{
    public static void Main(string[] args)
    {
        var point = Enum.Parse<CrashPoint>(args[1]);
        using var table = Trade.Open(args[0]);
        table.Insert(new(1, "A", 10));
        table.Insert(new(2, "B", 20));
        table.Insert(new(3, "C", 30));
        if (point != CrashPoint.WalOnly)
            table.Checkpoint();

        table.Upsert(new(1, "X", 50) { Memo = new string('x', 16384) });
        table.Delete(2);
        table.Insert(new(4, "B", 40));

        if (point == CrashPoint.DuringCheckpoint)
        {
            Trade.PauseOnSnapshot = true;
            table.Checkpoint();
            throw new InvalidOperationException("Checkpoint finished without reaching the crash barrier.");
        }
        Pause("writes acknowledged");
    }

    internal static void Pause(string message)
    {
        Console.WriteLine(message);
        Console.Out.Flush();
        // Redirected stdin keeps us alive until the test kills this process.
        // If the test runner itself exits, the pipe closes and we exit too.
        Console.ReadLine();
        throw new InvalidOperationException("The parent closed the crash barrier.");
    }
}
