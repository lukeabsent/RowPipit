namespace RowPipit.Tests;

internal static class ProcessExit
{
    // Process termination can signal before Windows closes the last kernel file
    // handle. Wait for the two actual files, without removing or bypassing the lease.
    public static async Task WaitForFilesAsync(string path)
    {
        if (!OperatingSystem.IsWindows()) return;
        foreach (var file in new[] { path + ".lock", path })
        {
            for (int attempt = 0; ; attempt++)
            {
                try
                {
                    using var probe = File.Open(file, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
                    break;
                }
                catch (IOException e) when (e.HResult == unchecked((int)0x80070020) && attempt < 200)
                {
                    await Task.Delay(50);
                }
            }
        }
    }
}
