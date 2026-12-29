param(
    [string[]] $Boundaries = @(
        'after-coordinator-intent-persisted',
        'after-w5-projection',
        'after-w5-operation-prepared',
        'after-c-reservation-persisted',
        'after-dispatch-claim-unknown',
        'after-acknowledgement-persisted',
        'after-fill-persisted',
        'after-averaging-first-b06-event-persisted',
        'after-averaging-deal-version-persisted'
    ),
    [switch] $SkipBuild,
    [switch] $KeepData,
    [string] $EvidencePath
)

$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.Net.Http
$sourceRoot = Split-Path -Parent $PSScriptRoot
$hostProject = Join-Path $sourceRoot 'src\FourCommas.Host\FourCommas.Host.csproj'
$hostDll = Join-Path $sourceRoot 'src\FourCommas.Host\bin\Debug\net10.0\FourCommas.Host.dll'
$dotnetPath = 'D:\44COMMAS\_tools\dotnet-10.0.404\dotnet.exe'
$pairingCode = 'R7-Disposable-Local-Pairing-' + [Guid]::NewGuid().ToString('N')
$createdRoots = [System.Collections.Generic.List[string]]::new()
$results = [System.Collections.Generic.List[object]]::new()
$script:SqliteInitialized = $false

function Assert-R7Condition {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) { throw $Message }
}

function Start-R7Host {
    param([string] $DataRoot, [int] $Port, [string] $CrashAt, [string] $LogPrefix)
    $values = @{
        ASPNETCORE_ENVIRONMENT = 'Development'
        LocalDataRoot = $DataRoot
        OfflineBcd__Enabled = 'true'
        LocalHost__Port = [string]$Port
        LocalAuth__BootstrapCode = $pairingCode
        LocalAccount__AccountId = 'c824b0b4-2f4d-40c3-8a46-e337d88e181d'
        LocalAccount__AccountScope = 'c824b0b4-2f4d-40c3-8a46-e337d88e181d'
        LocalAccount__Environment = 'SYNTHETIC'
        FOURCOMMAS_R6_CRASH_TESTING = 'enabled'
    }
    if ($CrashAt) { $values.FOURCOMMAS_R6_CRASH_AT = $CrashAt }
    $previous = @{}
    foreach ($key in $values.Keys) {
        $previous[$key] = [Environment]::GetEnvironmentVariable($key, 'Process')
        [Environment]::SetEnvironmentVariable($key, $values[$key], 'Process')
    }
    try {
        return Start-Process -FilePath $dotnetPath -ArgumentList @($hostDll) `
            -WorkingDirectory (Split-Path -Parent $hostDll) -WindowStyle Hidden -PassThru `
            -RedirectStandardOutput "$LogPrefix.stdout.log" -RedirectStandardError "$LogPrefix.stderr.log"
    }
    finally {
        foreach ($key in $values.Keys) {
            [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process')
        }
    }
}

function Wait-R7Host {
    param([System.Diagnostics.Process] $Process, [int] $Port)
    $uri = "http://127.0.0.1:$Port/health"
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $Process.Refresh()
        if ($Process.HasExited) { throw "Host $($Process.Id) exited before health was ready (exit=$($Process.ExitCode))." }
        try {
            $health = Invoke-RestMethod -Method Get -Uri $uri -TimeoutSec 2
            if ($health.status -in @('local-host-ready', 'local-host-degraded')) { return $health }
        }
        catch { Start-Sleep -Milliseconds 250 }
    }
    throw "Host did not become ready at $uri."
}

function Stop-R7Host {
    param([System.Diagnostics.Process] $Process)
    if ($null -eq $Process) { return }
    $Process.Refresh()
    if (-not $Process.HasExited) {
        $Process.Kill()
        [void]$Process.WaitForExit(15000)
    }
}

function New-R7Session {
    param([int] $Port)
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.CookieContainer = [System.Net.CookieContainer]::new()
    $handler.UseCookies = $true
    $handler.AllowAutoRedirect = $true
    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(15)
    $form = [System.Net.Http.StringContent]::new("code=$([Uri]::EscapeDataString($pairingCode))",
        [Text.Encoding]::UTF8, 'application/x-www-form-urlencoded')
    $response = $client.PostAsync("http://127.0.0.1:$Port/auth/session", $form).GetAwaiter().GetResult()
    if (-not $response.IsSuccessStatusCode) {
        $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        $client.Dispose()
        throw "Local pairing failed with HTTP $([int]$response.StatusCode): $body"
    }
    [pscustomobject]@{ Client = $client; Handler = $handler }
}

function Invoke-R7Get {
    param([int] $Port, [psobject] $Session, [string] $Path)
    $response = $Session.Client.GetAsync("http://127.0.0.1:$Port$Path").GetAwaiter().GetResult()
    $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if (-not $response.IsSuccessStatusCode) { throw "GET $Path returned HTTP $([int]$response.StatusCode): $body" }
    if ([string]::IsNullOrWhiteSpace($body)) { return $null }
    ConvertFrom-Json -InputObject $body
}

function Invoke-R7Post {
    param([int] $Port, [psobject] $Session, [string] $Path, [string] $JsonBody)
    $content = if ($null -eq $JsonBody) { $null } else {
        [System.Net.Http.StringContent]::new($JsonBody, [Text.Encoding]::UTF8, 'application/json')
    }
    $response = $Session.Client.PostAsync("http://127.0.0.1:$Port$Path", $content).GetAwaiter().GetResult()
    $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    $value = if ([string]::IsNullOrWhiteSpace($body)) { $null } else { ConvertFrom-Json -InputObject $body }
    [pscustomobject]@{ Status = [int]$response.StatusCode; Success = $response.IsSuccessStatusCode; Body = $body; Value = $value }
}

function Get-R7Items {
    param([object] $Value)
    if ($null -eq $Value) { return @() }
    if ($Value -is [string] -or $Value -isnot [System.Collections.IEnumerable]) { return @($Value) }
    $items = [System.Collections.Generic.List[object]]::new()
    foreach ($item in $Value) { $items.Add($item) }
    return $items.ToArray()
}

function Initialize-R7Sqlite {
    if ($script:SqliteInitialized) { return }
    $hostBin = Split-Path -Parent $hostDll
    $nativeDirectory = Join-Path $hostBin 'runtimes\win-x64\native'
    $env:PATH = $nativeDirectory + [IO.Path]::PathSeparator + $env:PATH
    Add-Type -Path (Join-Path $hostBin 'SQLitePCLRaw.batteries_v2.dll')
    Add-Type -Path (Join-Path $hostBin 'Microsoft.Data.Sqlite.dll')
    [SQLitePCL.Batteries_V2]::Init()
    $script:SqliteInitialized = $true
}

function Get-R7CState {
    param([string] $DataRoot)
    Initialize-R7Sqlite
    $path = Join-Path (Join-Path $DataRoot '4Commas') 'offline-bcd-c.sqlite'
    $builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
    $builder.DataSource = [IO.Path]::GetFullPath($path)
    $builder.Mode = [Microsoft.Data.Sqlite.SqliteOpenMode]::ReadOnly
    $builder.Pooling = $false
    $connection = [Microsoft.Data.Sqlite.SqliteConnection]::new($builder.ToString())
    $reservations = [System.Collections.Generic.List[object]]::new()
    try {
        $connection.Open()
        $capacityCommand = $connection.CreateCommand()
        $capacityCommand.CommandText = @'
SELECT c.version,c.reserved_count,
       (SELECT count(*) FROM c_reservation_state WHERE current_status IN ('HELD','UNKNOWN'))
FROM c_capacity c WHERE c.id=1
'@
        $reader = $capacityCommand.ExecuteReader()
        if (-not $reader.Read()) { throw 'Synthetic C capacity row is missing.' }
        $capacity = [pscustomobject]@{ version = $reader.GetInt32(0); reservedCount = $reader.GetInt32(1); activeHolds = $reader.GetInt32(2) }
        $reader.Dispose(); $capacityCommand.Dispose()
        $command = $connection.CreateCommand()
        $command.CommandText = @'
SELECT r.operation_id,r.request_digest,r.receipt_json,s.current_status,s.state_version
FROM c_reservations r JOIN c_reservation_state s ON s.operation_id=r.operation_id
ORDER BY r.operation_id
'@
        $reader = $command.ExecuteReader()
        while ($reader.Read()) {
            $receipt = ConvertFrom-Json -InputObject $reader.GetString(2)
            $reservations.Add([pscustomobject]@{
                operationId = $reader.GetString(0); requestDigest = $reader.GetString(1)
                intentId = $receipt.Scope.BIntentId; clientOrderId = $receipt.Scope.ClientOrderId
                reservationId = $receipt.ReservationId; receiptId = $receipt.ReceiptId
                amountNumerator = $receipt.AmountNumerator; amountDenominator = $receipt.AmountDenominator
                currentStatus = $reader.GetString(3); stateVersion = $reader.GetInt32(4)
            })
        }
        $reader.Dispose(); $command.Dispose()
    }
    finally { $connection.Dispose() }
    [pscustomobject]@{ capacity = $capacity; reservations = @($reservations.ToArray()) }
}

function Get-R7Coordinator {
    param([string] $DataRoot)
    Initialize-R7Sqlite
    $path = Join-Path (Join-Path $DataRoot '4Commas') 'coordinator.sqlite'
    $builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
    $builder.DataSource = [IO.Path]::GetFullPath($path)
    $builder.Mode = [Microsoft.Data.Sqlite.SqliteOpenMode]::ReadOnly
    $builder.Pooling = $false
    $connection = [Microsoft.Data.Sqlite.SqliteConnection]::new($builder.ToString())
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = 'SELECT scope_key,state_version,snapshot_json,snapshot_sha256 FROM dca_coordinator_journal ORDER BY scope_key'
        $reader = $command.ExecuteReader()
        $rows = [System.Collections.Generic.List[object]]::new()
        while ($reader.Read()) {
            $snapshot = ConvertFrom-Json -InputObject $reader.GetString(2)
            $rows.Add([pscustomobject]@{
                scopeKey = $reader.GetString(0); stateVersion = $reader.GetInt64(1)
                snapshotSha256 = $reader.GetString(3); snapshot = $snapshot
            })
        }
        $reader.Dispose(); $command.Dispose()
        if ($rows.Count -ne 1) { throw "Expected one isolated coordinator snapshot, found $($rows.Count)." }
        return $rows[0]
    }
    finally { $connection.Dispose() }
}

function New-R7Bot {
    param([int] $Port, [psobject] $Session, [string] $Name)
    $body = @{
        name = $Name; symbol = 'BTCUSDT'; initialPrice = '100'; baseQuoteAmount = '25'
        averagingOrderCount = 2; averagingMode = 'Position'; sizingMethod = 'FixedCoin'
        priceDeviationPercent = '5'; priceDeviationMultiplier = '1'; volumeMultiplier = '1'; side = 'Long'
    } | ConvertTo-Json -Compress
    $result = Invoke-R7Post -Port $Port -Session $Session -Path '/api/v1/bots' -JsonBody $body
    if (-not $result.Success) { throw "Bot creation returned HTTP $($result.Status): $($result.Body)" }
    return $result.Value
}

function Invoke-R7AveragingBoundary {
    param([string] $Boundary, [string] $TempRoot, [int] $Port)
    $runRoot = Join-Path $TempRoot ("4Commas-R7-Disposable-{0}-{1}" -f (Get-Date -Format 'yyyyMMddHHmmssfff'), $Boundary)
    if (Test-Path -LiteralPath $runRoot) { throw "Disposable root unexpectedly exists: $runRoot" }
    [void](New-Item -ItemType Directory -Path $runRoot)
    $createdRoots.Add($runRoot)
    $host1 = $null; $host2 = $null; $host3 = $null
    $session1 = $null; $session2 = $null; $session3 = $null; $session4 = $null
    try {
        $host1 = Start-R7Host -DataRoot $runRoot -Port $Port -CrashAt $null -LogPrefix (Join-Path $runRoot 'entry')
        [void](Wait-R7Host -Process $host1 -Port $Port)
        $session1 = New-R7Session -Port $Port
        $status1 = Invoke-R7Get -Port $Port -Session $session1 -Path '/api/v1/recovery/status'
        Assert-R7Condition ($status1.MutationsAllowed -eq $true) "Entry process was not mutation-ready for $Boundary."
        $bot = New-R7Bot -Port $Port -Session $session1 -Name "R7 AO crash $Boundary"
        $entryResponse = Invoke-R7Post -Port $Port -Session $session1 `
            -Path "/api/v1/bots/$($bot.id)/synthetic-activate" -JsonBody $null
        if (-not $entryResponse.Success) { throw "Entry activation failed for ${Boundary}: $($entryResponse.Body)" }
        $dealId = [string]$entryResponse.Value.dealId
        $entryEvents = @(Get-R7Items (Invoke-R7Get -Port $Port -Session $session1 -Path "/api/v1/financial/events?dealId=$dealId"))
        Assert-R7Condition ($entryEvents.Count -eq 6) "Entry fixture did not produce six baseline events for $Boundary."
        $cEntry = Get-R7CState -DataRoot $runRoot
        Assert-R7Condition ($cEntry.reservations.Count -eq 1 -and $cEntry.reservations[0].currentStatus -eq 'HELD') `
            "Entry fixture did not retain one HELD C reservation for $Boundary."
        Stop-R7Host -Process $host1
        $host1 = $null
        $session1.Client.Dispose(); $session1 = $null

        $host2 = Start-R7Host -DataRoot $runRoot -Port $Port -CrashAt $Boundary -LogPrefix (Join-Path $runRoot 'averaging-crash')
        [void](Wait-R7Host -Process $host2 -Port $Port)
        $session2 = New-R7Session -Port $Port
        $preStatus = Invoke-R7Get -Port $Port -Session $session2 -Path '/api/v1/recovery/status'
        Assert-R7Condition ($preStatus.MutationsAllowed -eq $true) "Pre-averaging recovery was not mutation-ready for $Boundary."
        try {
            [void](Invoke-R7Post -Port $Port -Session $session2 `
                -Path "/api/v1/deals/$dealId/synthetic-averaging/1" -JsonBody $null)
        }
        catch { }
        $host2.Refresh()
        if (-not $host2.WaitForExit(20000)) {
            Stop-R7Host -Process $host2
            throw "Crash boundary $Boundary did not terminate the Host process."
        }
        Assert-R7Condition ($host2.HasExited) "Host remained active after averaging boundary $Boundary."
        $markerPath = Join-Path $runRoot ".4commas-r6-crash-$Boundary-$($host2.Id).json"
        Assert-R7Condition (Test-Path -LiteralPath $markerPath -PathType Leaf) "Crash marker missing for averaging boundary $Boundary."
        $marker = Get-Content -LiteralPath $markerPath -Raw | ConvertFrom-Json
        Assert-R7Condition ($marker.boundary -eq $Boundary -and $marker.reached -eq $true -and $marker.dealId -eq $dealId) `
            "Crash marker identity did not match $Boundary."

        $host3 = Start-R7Host -DataRoot $runRoot -Port $Port -CrashAt $null -LogPrefix (Join-Path $runRoot 'restart-one')
        $restartHealth = Wait-R7Host -Process $host3 -Port $Port
        $session3 = New-R7Session -Port $Port
        $status3 = Invoke-R7Get -Port $Port -Session $session3 -Path '/api/v1/recovery/status'
        $deals3 = @(Get-R7Items (Invoke-R7Get -Port $Port -Session $session3 -Path '/api/v1/deals'))
        $deal = @($deals3 | Where-Object { $_.id -eq $dealId } | Select-Object -First 1)
        Assert-R7Condition ($deal.Count -eq 1 -and $deal[0].state -eq 'SyntheticOpen') "Restart lost or changed the open deal at $Boundary."
        $events3 = @(Get-R7Items (Invoke-R7Get -Port $Port -Session $session3 -Path "/api/v1/financial/events?dealId=$dealId"))
        $settlements3 = @(Get-R7Items (Invoke-R7Get -Port $Port -Session $session3 -Path '/api/v1/financial/settlements') |
            Where-Object { $_.dealId -eq $dealId })
        $c3 = Get-R7CState -DataRoot $runRoot
        $journal3 = Get-R7Coordinator -DataRoot $runRoot
        $snapshot3 = $journal3.snapshot
        $intents3 = @($snapshot3.Intents | Sort-Object LadderIndex)
        Assert-R7Condition ($intents3.Count -eq 2) "Restart has $($intents3.Count) coordinator intents at $Boundary, expected entry and AO1."
        $entryOrder = @($intents3 | Where-Object { $_.Intent.Kind -eq 0 })
        $averagingOrder = @($intents3 | Where-Object { $_.Intent.Kind -eq 1 -and $_.LadderIndex -eq 1 })
        Assert-R7Condition ($entryOrder.Count -eq 1 -and $averagingOrder.Count -eq 1) `
            "Coordinator order roles are ambiguous at ${Boundary}: $($intents3 | ConvertTo-Json -Depth 8 -Compress)"
        $expectedAoState = switch ($Boundary) {
            'after-dispatch-claim-unknown' { 1 }
            'after-acknowledgement-persisted' { 2 }
            { $_ -in @('after-fill-persisted', 'after-averaging-first-b06-event-persisted', 'after-averaging-deal-version-persisted') } { 4 }
            default { 0 }
        }
        Assert-R7Condition ($averagingOrder[0].State -eq $expectedAoState) `
            "AO1 state at $Boundary was $($averagingOrder[0].State), expected numeric state $expectedAoState."
        Assert-R7Condition ($entryOrder[0].State -eq 4 -and $snapshot3.ExposureKnown) "Entry exposure changed at $Boundary."
        Assert-R7Condition ($c3.capacity.reservedCount -eq $c3.reservations.Count -and
            $c3.capacity.activeHolds -eq $c3.reservations.Count) "C capacity totals disagree at $Boundary."
        Assert-R7Condition (@($c3.reservations | ForEach-Object { $_.reservationId } | Sort-Object -Unique).Count -eq $c3.reservations.Count) `
            "Duplicate C reservation identities at $Boundary."
        Assert-R7Condition (@($c3.reservations | ForEach-Object { $_.receiptId } | Sort-Object -Unique).Count -eq $c3.reservations.Count) `
            "Duplicate C receipt identities at $Boundary."
        $entryReservation = @($c3.reservations | Where-Object { $_.clientOrderId -eq $entryOrder[0].Intent.IdempotencyKey })
        $aoReservation = @($c3.reservations | Where-Object { $_.clientOrderId -eq $averagingOrder[0].Intent.IdempotencyKey })
        Assert-R7Condition ($entryReservation.Count -eq 1 -and $entryReservation[0].currentStatus -eq 'HELD') `
            "Entry C reservation is missing or changed at $Boundary."
        $fillStage = $Boundary -in @('after-fill-persisted', 'after-averaging-first-b06-event-persisted', 'after-averaging-deal-version-persisted')
        $cExpected = if ($Boundary -in @('after-c-reservation-persisted', 'after-dispatch-claim-unknown', 'after-acknowledgement-persisted') -or $fillStage) { 2 } else { 1 }
        Assert-R7Condition ($c3.reservations.Count -eq $cExpected) "C has $($c3.reservations.Count) reservations at $Boundary; expected $cExpected."
        if ($cExpected -eq 2) {
            Assert-R7Condition ($aoReservation.Count -eq 1 -and $aoReservation[0].currentStatus -eq 'HELD') `
                "AO1 C reservation is missing or not HELD at $Boundary."
        }
        Assert-R7Condition ($settlements3.Count -eq 1) "Entry settlement changed at $Boundary."
        $aoFillIdentities = @($snapshot3.Fills | Where-Object { $_.IntentId -eq $averagingOrder[0].Intent.Id } |
            ForEach-Object { "synthetic-coordinator-fill:$(([Guid]$_.EventId).ToString('N'))" })
        $aoEvents3 = @($events3 | Where-Object { $aoFillIdentities -contains $_.eventIdentity })
        $expectedAoEvents = if ($fillStage) { 1 } else { 0 }
        Assert-R7Condition ($events3.Count -eq (6 + $expectedAoEvents) -and $aoEvents3.Count -eq $expectedAoEvents) `
            "B06 count at $Boundary was total=$($events3.Count), AO=$($aoEvents3.Count); expected total=$((6 + $expectedAoEvents)), AO=$expectedAoEvents."

        if ($fillStage) {
            Assert-R7Condition ($status3.MutationsAllowed -eq $true -and $status3.UnknownCount -eq 0) `
                "Filled AO1 did not recover to a mutation-ready state at $Boundary."
            $duplicate = Invoke-R7Post -Port $Port -Session $session3 `
                -Path "/api/v1/deals/$dealId/synthetic-averaging/1" -JsonBody $null
            if (-not $duplicate.Success -or $duplicate.Value.replayed -ne $true -or
                $duplicate.Value.intentId -ne $averagingOrder[0].Intent.Id)
                { throw "Filled AO replay changed identity or failed at ${Boundary}: $($duplicate.Body)" }
        }
        else {
            Assert-R7Condition ($status3.MutationsAllowed -eq $false) "Unfilled AO boundary $Boundary incorrectly enabled mutations."
            if ($Boundary -eq 'after-dispatch-claim-unknown') {
                Assert-R7Condition ($status3.UnknownCount -ge 1) 'UNKNOWN averaging order was not retained.'
            }
            $retry = Invoke-R7Post -Port $Port -Session $session3 `
                -Path "/api/v1/deals/$dealId/synthetic-averaging/1" -JsonBody $null
            Assert-R7Condition (-not $retry.Success) "Held AO boundary $Boundary accepted another averaging attempt."
        }

        Stop-R7Host -Process $host3
        $host3 = $null
        $session3.Client.Dispose(); $session3 = $null
        $host3 = Start-R7Host -DataRoot $runRoot -Port $Port -CrashAt $null -LogPrefix (Join-Path $runRoot 'restart-two')
        [void](Wait-R7Host -Process $host3 -Port $Port)
        $session4 = New-R7Session -Port $Port
        $status4 = Invoke-R7Get -Port $Port -Session $session4 -Path '/api/v1/recovery/status'
        $events4 = @(Get-R7Items (Invoke-R7Get -Port $Port -Session $session4 -Path "/api/v1/financial/events?dealId=$dealId"))
        $c4 = Get-R7CState -DataRoot $runRoot
        $journal4 = Get-R7Coordinator -DataRoot $runRoot
        Assert-R7Condition ($journal3.snapshotSha256 -ceq $journal4.snapshotSha256) "Repeated restart changed Coordinator snapshot at $Boundary."
        Assert-R7Condition ($events3.Count -eq $events4.Count -and
            (@($events3 | Sort-Object eventIdentity | ForEach-Object { "$($_.eventIdentity)|$($_.payloadDigest)" }) -join ';') -ceq
            (@($events4 | Sort-Object eventIdentity | ForEach-Object { "$($_.eventIdentity)|$($_.payloadDigest)" }) -join ';')) `
            "Repeated restart changed B06 fill identities or payloads at $Boundary."
        Assert-R7Condition ((ConvertTo-Json -InputObject $c3 -Depth 10 -Compress) -ceq
            (ConvertTo-Json -InputObject $c4 -Depth 10 -Compress)) "Repeated restart changed C identities or counts at $Boundary."
        if ($fillStage) {
            Assert-R7Condition ($status4.MutationsAllowed -eq $true -and $status4.UnknownCount -eq 0) `
                "Filled AO lost its replayed state after second restart at $Boundary."
        }
        else {
            Assert-R7Condition ($status4.MutationsAllowed -eq $false) "Unfilled AO hold cleared on second restart at $Boundary."
            if ($Boundary -eq 'after-dispatch-claim-unknown') {
                Assert-R7Condition ($status4.UnknownCount -ge 1) 'UNKNOWN averaging order was retried after second restart.'
            }
        }

        $results.Add([pscustomobject][ordered]@{
            boundary = $Boundary; marker = [IO.Path]::GetFileName($markerPath)
            dealId = $dealId; entryIntentId = $entryOrder[0].Intent.Id; averagingIntentId = $averagingOrder[0].Intent.Id
            averagingCoordinatorState = $averagingOrder[0].State; mutationGateAfterRestart = $status3.MutationsAllowed
            unknownCountAfterRestart = $status3.UnknownCount; cReservationCount = $c3.reservations.Count
            heldReservations = $c3.reservations.Count; financialEventCount = $events3.Count
            averagingFinancialEventCount = $aoEvents3.Count; settlementCount = $settlements3.Count
            coordinatorSnapshotSha256 = $journal3.snapshotSha256; repeatedRestartStable = $true
            result = if ($fillStage) { 'PASS_FILLED_REPLAYED_HELD' } elseif ($Boundary -eq 'after-dispatch-claim-unknown') { 'PASS_UNKNOWN_HELD_NO_RETRY' } else { 'PASS_UNFILLED_HELD_NO_RETRY' }
        })
        Stop-R7Host -Process $host3; $host3 = $null
        $session4.Client.Dispose(); $session4 = $null
    }
    finally {
        Stop-R7Host -Process $host1; Stop-R7Host -Process $host2; Stop-R7Host -Process $host3
        if ($null -ne $session1) { $session1.Client.Dispose() }
        if ($null -ne $session2) { $session2.Client.Dispose() }
        if ($null -ne $session3) { $session3.Client.Dispose() }
        if ($null -ne $session4) { $session4.Client.Dispose() }
    }
}

try {
    if (-not (Test-Path -LiteralPath $dotnetPath -PathType Leaf)) { throw "Pinned SDK not found: $dotnetPath" }
    if (-not $SkipBuild) {
        & $dotnetPath build $hostProject --no-restore -p:RestoreLockedMode=true -c Release -p:R6SyntheticCrashTesting=false
        if ($LASTEXITCODE -ne 0) { throw "Default Release Host build failed: $LASTEXITCODE" }
        & $dotnetPath build $hostProject --no-restore -p:RestoreLockedMode=true -c Debug -p:R6SyntheticCrashTesting=true
        if ($LASTEXITCODE -ne 0) { throw "Crash-enabled Debug Host build failed: $LASTEXITCODE" }
    }
    if (-not (Test-Path -LiteralPath $hostDll -PathType Leaf)) { throw "Host assembly not found: $hostDll" }
    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    foreach ($boundary in $Boundaries) {
        $port = 49700 + ($results.Count % 150)
        Invoke-R7AveragingBoundary -Boundary $boundary -TempRoot $tempRoot -Port $port
    }
    if (-not $EvidencePath) {
        $EvidencePath = Join-Path (Split-Path -Parent $sourceRoot) 'R7_STAGE_A_TEST_RESULTS\R7_Averaging_ProcessCrashMatrix_20261217.json'
    }
    [void](New-Item -ItemType Directory -Force -Path (Split-Path -Parent $EvidencePath))
    $evidence = [pscustomobject][ordered]@{
        suite = 'R7 synthetic averaging process crash/restart matrix'
        executedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
        sdk = (& $dotnetPath --version)
        hostBuild = 'Debug with R6_SYNTHETIC_CRASH_TESTING; standard Release remains without the crash define'
        scope = 'Disposable local SQLite and SYNTHETIC account only; no external connector or network order'
        scenarios = $results.ToArray()
        totals = [pscustomobject]@{
            scenarios = $results.Count
            unfilledHolds = @($results | Where-Object result -eq 'PASS_UNFILLED_HELD_NO_RETRY').Count
            unknownHolds = @($results | Where-Object result -eq 'PASS_UNKNOWN_HELD_NO_RETRY').Count
            filledReplays = @($results | Where-Object result -eq 'PASS_FILLED_REPLAYED_HELD').Count
            failures = 0
        }
    }
    $evidence | ConvertTo-Json -Depth 12 | Set-Content -LiteralPath $EvidencePath -Encoding utf8
    Write-Output "PASS $($results.Count) averaging process crash/restart scenarios. Evidence: $EvidencePath"
    Get-Content -LiteralPath $EvidencePath -Raw
}
finally {
    if (-not $KeepData) {
        $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
        foreach ($root in $createdRoots) {
            $fullRoot = [IO.Path]::GetFullPath($root)
            $leaf = [IO.Path]::GetFileName($fullRoot)
            $parent = [IO.Path]::GetDirectoryName($fullRoot).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
            if ($leaf.StartsWith('4Commas-R7-Disposable-', [StringComparison]::OrdinalIgnoreCase) -and
                [string]::Equals($parent, $tempRoot, [StringComparison]::OrdinalIgnoreCase) -and
                (Test-Path -LiteralPath $fullRoot)) {
                $attributes = [IO.File]::GetAttributes($fullRoot)
                $reparsePoints = @(Get-ChildItem -LiteralPath $fullRoot -Force -Recurse -ErrorAction Stop |
                    Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 })
                if (($attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $reparsePoints.Count -eq 0) {
                    Remove-Item -LiteralPath $fullRoot -Recurse -Force
                }
            }
        }
    }
}
