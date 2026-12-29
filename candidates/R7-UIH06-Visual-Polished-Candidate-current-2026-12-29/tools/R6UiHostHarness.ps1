param(
    [string] $DataRoot = (Join-Path ([IO.Path]::GetTempPath()) ("4Commas-R6-Disposable-UI-{0}" -f [Guid]::NewGuid().ToString('N'))),
    [int] $Port = 49540,
    [string] $PairingCode = 'R6-UI-Local-Test-Pairing-5904'
)

$ErrorActionPreference = 'Stop'
$sourceRoot = Split-Path -Parent $PSScriptRoot
$hostDll = Join-Path $sourceRoot 'src\FourCommas.Host\bin\Debug\net10.0\FourCommas.Host.dll'
$dotnetPath = 'D:\44COMMAS\_tools\dotnet-10.0.404\dotnet.exe'
if (-not (Test-Path -LiteralPath $hostDll -PathType Leaf)) { throw "Host assembly not found at $hostDll." }
if (-not (Test-Path -LiteralPath $DataRoot)) { [void](New-Item -ItemType Directory -Path $DataRoot) }

$values = @{
    ASPNETCORE_ENVIRONMENT = 'Development'
    LocalDataRoot = $DataRoot
    OfflineBcd__Enabled = 'true'
    LocalHost__Port = [string]$Port
    LocalAuth__BootstrapCode = $PairingCode
    LocalAccount__AccountId = 'c824b0b4-2f4d-40c3-8a46-e337d88e181d'
    LocalAccount__AccountScope = 'c824b0b4-2f4d-40c3-8a46-e337d88e181d'
    LocalAccount__Environment = 'SYNTHETIC'
}
$previous = @{}
foreach ($key in $values.Keys) {
    $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
    [Environment]::SetEnvironmentVariable($key, $values[$key], 'Process')
}
try {
    $process = Start-Process -FilePath $dotnetPath -ArgumentList @($hostDll) `
        -WorkingDirectory (Split-Path -Parent $hostDll) -WindowStyle Hidden -PassThru `
        -RedirectStandardOutput (Join-Path $DataRoot 'ui-host.stdout.log') `
        -RedirectStandardError (Join-Path $DataRoot 'ui-host.stderr.log')
}
finally {
    foreach ($key in $values.Keys) {
        [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process')
    }
}

for ($attempt = 0; $attempt -lt 100; $attempt++) {
    $process.Refresh()
    if ($process.HasExited) { throw "Host process $($process.Id) exited with code $($process.ExitCode)." }
    try {
        $health = Invoke-RestMethod -Method Get -Uri "http://127.0.0.1:$Port/health" -TimeoutSec 2
        if ($health.status -in @('local-host-ready', 'local-host-degraded')) { break }
    }
    catch { Start-Sleep -Milliseconds 250 }
}
if (-not $health) { throw "Host did not become ready on port $Port." }
[pscustomobject]@{
    processId = $process.Id
    port = $Port
    dataRoot = [IO.Path]::GetFullPath($DataRoot)
    status = $health.status
} | ConvertTo-Json -Compress
