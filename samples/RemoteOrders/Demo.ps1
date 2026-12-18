# Run from a checkout after building the solution in Release mode.
param([ValidateRange(1, 100)][int]$Clients = 10)
$ErrorActionPreference = 'Stop'
$server = (Resolve-Path (Join-Path $PSScriptRoot '../../src/RowPipit.Host/bin/Release/net10.0/RowPipit.Host.dll')).Path
$sample = (Resolve-Path (Join-Path $PSScriptRoot 'bin/Release/net10.0/RemoteOrders.dll')).Path
$data = Join-Path ([IO.Path]::GetTempPath()) ('RowPipit-demo-' + [Guid]::NewGuid())
$original = $env:ROWPIPIT_API_KEY

try {
    $env:ROWPIPIT_API_KEY = [Guid]::NewGuid().ToString('N')
    Write-Output "Demo data: $data"
    foreach ($round in 'write', 'verify') {
        $info = [Diagnostics.ProcessStartInfo]::new('dotnet', ('"' + $server + '" --urls http://127.0.0.1:0 --data "' + $data + '"'))
        $info.UseShellExecute = $false
        $info.CreateNoWindow = $true
        $info.RedirectStandardOutput = $true
        $child = [Diagnostics.Process]::Start($info)
        try {
            $ready = $child.StandardOutput.ReadLineAsync()
            if (!$ready.Wait(30000) -or $ready.Result -notmatch '^READY http://127[.]0[.]0[.]1:[0-9]+$') {
                throw 'The server did not report a loopback endpoint.'
            }
            $url = $ready.Result.Substring(6)
            Write-Output "Server $($child.Id) at $url ($round)"
            if ($round -eq 'write') {
                dotnet $sample $url $Clients 1
            } else {
                dotnet $sample $url $Clients 1 --verify
            }
            if ($LASTEXITCODE) { throw 'Client checks failed.' }
        } finally {
            # Only terminate the server this demo started, never an existing listener.
            if (!$child.HasExited) { $child.Kill(); $child.WaitForExit() }
            $child.Dispose()
        }
    }
} finally {
    $env:ROWPIPIT_API_KEY = $original
}
