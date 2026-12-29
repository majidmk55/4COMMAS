param(
    [string[]] $Boundaries = @(
        'after-deal-persisted',
        'after-coordinator-intent-persisted',
        'after-w5-projection',
        'after-w5-operation-prepared',
        'after-c-reservation-persisted',
        'after-dispatch-claim-unknown',
        'after-acknowledgement-persisted',
        'after-fill-persisted',
        'after-first-b06-event-persisted',
        'after-settlement-persisted',
        'after-deal-open-persisted'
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
$pairingCode = 'R6-Disposable-Local-Pairing-' + [Guid]::NewGuid().ToString('N')
$script:SqliteEvidenceInitialized = $false
$script:CreatedRoots = [System.Collections.Generic.List[string]]::new()
$results = [System.Collections.Generic.List[object]]::new()
$securityResults = [System.Collections.Generic.List[object]]::new()

function Start-R6DisposableHost {
    param([string] $DataRoot, [int] $Port, [string] $CrashAt, [string] $LogPrefix,
        [string] $HostAssembly = $hostDll)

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
    $stdoutPath = "$LogPrefix.stdout.log"
    $stderrPath = "$LogPrefix.stderr.log"
    try {
        return Start-Process -FilePath $dotnetPath -ArgumentList @($HostAssembly) -WorkingDirectory (Split-Path -Parent $HostAssembly) `
            -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdoutPath -RedirectStandardError $stderrPath
    }
    finally {
        foreach ($key in $values.Keys) {
            [Environment]::SetEnvironmentVariable($key, $previous[$key], 'Process')
        }
    }
}

function Wait-R6DisposableHost {
    param([System.Diagnostics.Process] $Process, [int] $Port)
    $uri = "http://127.0.0.1:$Port/health"
    for ($attempt = 0; $attempt -lt 100; $attempt++) {
        $Process.Refresh()
        if ($Process.HasExited) { throw "Host process $($Process.Id) exited before health became available with code $($Process.ExitCode)." }
        try {
            $health = Invoke-RestMethod -Method Get -Uri $uri -TimeoutSec 2
            if ($health.status -in @('local-host-ready', 'local-host-degraded')) { return $health }
        }
        catch { Start-Sleep -Milliseconds 250 }
    }
    throw "Host did not become ready at $uri."
}

function New-R6DisposableSession {
    param([int] $Port)
    $handler = [System.Net.Http.HttpClientHandler]::new()
    $handler.CookieContainer = [System.Net.CookieContainer]::new()
    $handler.UseCookies = $true
    $handler.AllowAutoRedirect = $true
    $client = [System.Net.Http.HttpClient]::new($handler)
    $client.Timeout = [TimeSpan]::FromSeconds(15)
    $form = [System.Net.Http.StringContent]::new("code=$([Uri]::EscapeDataString($pairingCode))",
        [Text.Encoding]::UTF8, 'application/x-www-form-urlencoded')
    $auth = $client.PostAsync("http://127.0.0.1:$Port/auth/session", $form).GetAwaiter().GetResult()
    if (-not $auth.IsSuccessStatusCode) {
        $body = $auth.Content.ReadAsStringAsync().GetAwaiter().GetResult()
        throw "Local pairing failed with HTTP $([int]$auth.StatusCode): $body"
    }
    [pscustomobject]@{ Client = $client; Handler = $handler }
}

function Stop-R6DisposableHost {
    param([System.Diagnostics.Process] $Process)
    if ($null -eq $Process) { return }
    $Process.Refresh()
    if (-not $Process.HasExited) {
        $Process.Kill()
        [void]$Process.WaitForExit(15000)
    }
}

function Get-R6Api {
    param([int] $Port, [psobject] $Session, [string] $Path)
    $response = $Session.Client.GetAsync("http://127.0.0.1:$Port$Path").GetAwaiter().GetResult()
    $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if (-not $response.IsSuccessStatusCode) { throw "GET $Path returned HTTP $([int]$response.StatusCode): $body" }
    ConvertFrom-Json -InputObject $body
}

function Add-R6CollectionItems {
    param([object] $Value, [System.Collections.Generic.List[object]] $Items)
    if ($null -eq $Value) { return }
    if ($Value -is [string] -or $Value -isnot [System.Collections.IEnumerable]) {
        $Items.Add($Value)
        return
    }
    foreach ($item in $Value) {
        Add-R6CollectionItems -Value $item -Items $Items
    }
}

function Get-R6CollectionItems {
    param([object] $Value)
    $items = [System.Collections.Generic.List[object]]::new()
    Add-R6CollectionItems -Value $Value -Items $items
    $items.ToArray()
}

function Initialize-R6SqliteEvidence {
    if ($script:SqliteEvidenceInitialized) { return }
    $hostBin = Split-Path -Parent $hostDll
    $nativeDirectory = Join-Path $hostBin 'runtimes\win-x64\native'
    $env:PATH = $nativeDirectory + [IO.Path]::PathSeparator + $env:PATH
    Add-Type -Path (Join-Path $hostBin 'SQLitePCLRaw.batteries_v2.dll')
    Add-Type -Path (Join-Path $hostBin 'Microsoft.Data.Sqlite.dll')
    [SQLitePCL.Batteries_V2]::Init()
    $script:SqliteEvidenceInitialized = $true
}

function Get-R6CReservationEvidence {
    param([string] $DataRoot)
    Initialize-R6SqliteEvidence
    $databasePath = Join-Path (Join-Path $DataRoot '4Commas') 'offline-bcd-c.sqlite'
    if (-not (Test-Path -LiteralPath $databasePath -PathType Leaf)) {
        throw "Synthetic C reservation database is missing at $databasePath."
    }
    $builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
    $builder.DataSource = [IO.Path]::GetFullPath($databasePath)
    $builder.Mode = [Microsoft.Data.Sqlite.SqliteOpenMode]::ReadOnly
    $builder.Pooling = $false
    $connection = [Microsoft.Data.Sqlite.SqliteConnection]::new($builder.ToString())
    $reservations = [System.Collections.Generic.List[object]]::new()
    $dispositions = [System.Collections.Generic.List[object]]::new()
    try {
        $connection.Open()
        $capacityCommand = $connection.CreateCommand()
        $capacityCommand.CommandText = @'
            SELECT c.version,c.reserved_count,
                (SELECT count(*) FROM c_reservation_state WHERE current_status IN ('HELD','UNKNOWN'))
            FROM c_capacity c WHERE c.id=1
'@
        $capacityReader = $capacityCommand.ExecuteReader()
        if (-not $capacityReader.Read()) { throw 'Synthetic C capacity row is missing.' }
        $capacity = [pscustomobject][ordered]@{
            version = $capacityReader.GetInt32(0)
            reservedCount = $capacityReader.GetInt32(1)
            activeHolds = $capacityReader.GetInt32(2)
        }
        $capacityReader.Dispose()
        $capacityCommand.Dispose()

        $reservationCommand = $connection.CreateCommand()
        $reservationCommand.CommandText = @'
            SELECT r.operation_id,r.request_digest,r.receipt_json,s.current_status,s.state_version,
                s.last_disposition_receipt_id,c.version,c.reserved_count
            FROM c_reservations r
            JOIN c_reservation_state s ON s.operation_id=r.operation_id
            CROSS JOIN c_capacity c
            WHERE c.id=1
            ORDER BY r.operation_id
'@
        $reservationReader = $reservationCommand.ExecuteReader()
        while ($reservationReader.Read()) {
            $receipt = ConvertFrom-Json -InputObject $reservationReader.GetString(2)
            $reservations.Add([pscustomobject][ordered]@{
                operationId = $reservationReader.GetString(0)
                intentId = $receipt.Scope.BIntentId
                clientOrderId = $receipt.Scope.ClientOrderId
                requestDigest = $reservationReader.GetString(1)
                reservationId = $receipt.ReservationId
                receiptId = $receipt.ReceiptId
                amountNumerator = $receipt.AmountNumerator
                amountDenominator = $receipt.AmountDenominator
                amountDimension = $receipt.AmountDimension
                amountUnit = $receipt.AmountUnit
                initialStatus = $receipt.ReservationStatus
                receiptDigest = $receipt.ReceiptDigest
                currentStatus = $reservationReader.GetString(3)
                stateVersion = $reservationReader.GetInt32(4)
                lastDispositionReceiptId = if ($reservationReader.IsDBNull(5)) { $null } else { $reservationReader.GetString(5) }
            })
        }
        $reservationReader.Dispose()
        $reservationCommand.Dispose()

        $dispositionCommand = $connection.CreateCommand()
        $dispositionCommand.CommandText = @'
            SELECT receipt_id,disposition_operation_id,operation_id,request_digest,receipt_digest,receipt_json
            FROM c_disposition_receipts
            ORDER BY receipt_id
'@
        $dispositionReader = $dispositionCommand.ExecuteReader()
        while ($dispositionReader.Read()) {
            $receipt = ConvertFrom-Json -InputObject $dispositionReader.GetString(5)
            $dispositions.Add([pscustomobject][ordered]@{
                receiptId = $dispositionReader.GetString(0)
                dispositionOperationId = $dispositionReader.GetString(1)
                operationId = $dispositionReader.GetString(2)
                requestDigest = $dispositionReader.GetString(3)
                receiptDigest = $dispositionReader.GetString(4)
                receipt = $receipt
            })
        }
        $dispositionReader.Dispose()
        $dispositionCommand.Dispose()
    }
    finally { $connection.Dispose() }

    [pscustomobject][ordered]@{
        capacity = $capacity
        reservations = @($reservations.ToArray())
        dispositionReceipts = @($dispositions.ToArray())
    }
}

function Get-R6CoordinatorEvidence {
    param([string] $DataRoot)
    Initialize-R6SqliteEvidence
    $databasePath = Join-Path (Join-Path $DataRoot '4Commas') 'coordinator.sqlite'
    if (-not (Test-Path -LiteralPath $databasePath -PathType Leaf)) {
        throw "Coordinator journal database is missing at $databasePath."
    }
    $builder = [Microsoft.Data.Sqlite.SqliteConnectionStringBuilder]::new()
    $builder.DataSource = [IO.Path]::GetFullPath($databasePath)
    $builder.Mode = [Microsoft.Data.Sqlite.SqliteOpenMode]::ReadOnly
    $builder.Pooling = $false
    $connection = [Microsoft.Data.Sqlite.SqliteConnection]::new($builder.ToString())
    try {
        $connection.Open()
        $command = $connection.CreateCommand()
        $command.CommandText = 'SELECT scope_key,schema_version,state_version,snapshot_json,snapshot_sha256 FROM dca_coordinator_journal ORDER BY scope_key'
        $reader = $command.ExecuteReader()
        $rows = [System.Collections.Generic.List[object]]::new()
        while ($reader.Read()) {
            $snapshot = ConvertFrom-Json -InputObject $reader.GetString(3)
            $rows.Add([pscustomobject][ordered]@{
                scopeKey = $reader.GetString(0)
                schemaVersion = $reader.GetInt32(1)
                stateVersion = $reader.GetInt64(2)
                snapshotSha256 = $reader.GetString(4)
                snapshot = $snapshot
            })
        }
        $reader.Dispose()
        $command.Dispose()
        if ($rows.Count -ne 1) { throw "Expected one isolated coordinator snapshot, found $($rows.Count)." }
        return $rows[0]
    }
    finally { $connection.Dispose() }
}

function Get-R6CoordinatorSnapshotEvidence {
    param([psobject] $JournalEvidence)
    $snapshot = $JournalEvidence.snapshot
    [pscustomobject][ordered]@{
        scopeKey = $JournalEvidence.scopeKey
        schemaVersion = $JournalEvidence.schemaVersion
        stateVersion = $JournalEvidence.stateVersion
        snapshotSha256 = $JournalEvidence.snapshotSha256
        complete = $snapshot.Complete
        version = $snapshot.Version
        sequence = $snapshot.Sequence
        intents = @($snapshot.Intents | Sort-Object { $_.Intent.Id } | ForEach-Object {
            [pscustomobject][ordered]@{
                intentId = $_.Intent.Id
                dealId = $_.Intent.DealId
                idempotencyKey = $_.Intent.IdempotencyKey
                requestedAmount = $_.Intent.RequestedAmount
                amountUnit = $_.Intent.AmountUnit
                state = $_.State
                sequence = $_.Sequence
                aggregateVersion = $_.AggregateVersion
                executedQuantity = $_.ExecutedQuantity
                remainingQuantity = $_.RemainingQuantity
            }
        })
        fills = @($snapshot.Fills | Sort-Object Sequence | ForEach-Object {
            [pscustomobject][ordered]@{
                eventId = $_.EventId
                sequence = $_.Sequence
                intentId = $_.IntentId
                venueFillId = $_.VenueFillId
                quantity = $_.Quantity
                quantityUnit = $_.QuantityUnit
                price = $_.Price
                filledAtUtc = $_.FilledAtUtc
                orderTerminalAfterFill = $_.OrderTerminalAfterFill
            }
        })
        acknowledgements = @($snapshot.Acknowledgements | Sort-Object EventId | ForEach-Object {
            [pscustomobject][ordered]@{
                eventId = $_.EventId
                intentId = $_.IntentId
                evidenceId = $_.EvidenceId
                source = $_.Source
                sequence = $_.Sequence
                observedAtUtc = $_.ObservedAtUtc
                expectedVersion = $_.ExpectedVersion
            }
        })
        exposureQuantity = $snapshot.ExposureQuantity
        exposureKnown = $snapshot.ExposureKnown
        quarantined = $snapshot.Quarantined
        quarantineReason = $snapshot.QuarantineReason
    }
}

function Invoke-R6ApiPost {
    param([int] $Port, [psobject] $Session, [string] $Path, [string] $JsonBody)
    $content = if ($null -eq $JsonBody) { $null } else {
        [System.Net.Http.StringContent]::new($JsonBody, [Text.Encoding]::UTF8, 'application/json')
    }
    $response = $Session.Client.PostAsync("http://127.0.0.1:$Port$Path", $content).GetAwaiter().GetResult()
    $body = $response.Content.ReadAsStringAsync().GetAwaiter().GetResult()
    if (-not $response.IsSuccessStatusCode) { throw "POST $Path returned HTTP $([int]$response.StatusCode): $body" }
    if ([string]::IsNullOrWhiteSpace($body)) { return $null }
    ConvertFrom-Json -InputObject $body
}

function Assert-R6Condition {
    param([bool] $Condition, [string] $Message)
    if (-not $Condition) { throw $Message }
}

function New-R6TestBot {
    param([int] $Port, [psobject] $Session, [string] $Name)
    $botBody = @{
        name = $Name
        symbol = 'BTCUSDT'
        initialPrice = '100'
        baseQuoteAmount = '100'
        averagingOrderCount = 0
        averagingMode = 'Position'
        sizingMethod = 'FixedOrderValue'
        priceDeviationPercent = $null
        priceDeviationMultiplier = $null
        volumeMultiplier = $null
        side = 'Long'
    } | ConvertTo-Json -Compress
    Invoke-R6ApiPost -Port $Port -Session $Session -Path '/api/v1/bots' -JsonBody $botBody
}

function Invoke-R6RejectedMarkerRootScenario {
    param([string] $Name, [string] $DataRoot, [string] $MarkerScanRoot, [int] $Port)
    $process = $null
    $session = $null
    try {
        $process = Start-R6DisposableHost -DataRoot $DataRoot -Port $Port -CrashAt 'after-deal-persisted' `
            -LogPrefix (Join-Path $MarkerScanRoot "marker-$Name")
        [void](Wait-R6DisposableHost -Process $process -Port $Port)
        $session = New-R6DisposableSession -Port $Port
        $bot = New-R6TestBot -Port $Port -Session $session -Name "R6 marker root $Name"
        try {
            Invoke-R6ApiPost -Port $Port -Session $session -Path "/api/v1/bots/$($bot.id)/synthetic-activate" -JsonBody $null | Out-Null
        }
        catch { }
        $process.Refresh()
        Assert-R6Condition (-not $process.HasExited) "Marker root rejection unexpectedly terminated the Host for $Name."
        $markers = @(Get-ChildItem -LiteralPath $MarkerScanRoot -Filter '.4commas-r6-crash-*.json' -File -ErrorAction SilentlyContinue)
        Assert-R6Condition ($markers.Count -eq 0) "Marker root restriction wrote a file for $Name."
        $securityResults.Add([pscustomobject]@{
            case = $Name
            hostSurvivedRequest = $true
            markerCount = 0
            result = 'PASS_REJECTED_UNAUTHORIZED_ROOT'
        })
    }
    finally {
        Stop-R6DisposableHost -Process $process
        if ($null -ne $session) { $session.Client.Dispose() }
    }
}

try {
    if (-not (Test-Path -LiteralPath $dotnetPath -PathType Leaf)) { throw "Pinned .NET SDK not found at $dotnetPath." }
    if (-not $SkipBuild) {
        & $dotnetPath build $hostProject --no-restore -p:RestoreLockedMode=true -c Release -p:R6SyntheticCrashTesting=false
        if ($LASTEXITCODE -ne 0) { throw "Default Release Host build failed with exit code $LASTEXITCODE." }
        & $dotnetPath build $hostProject --no-restore -p:RestoreLockedMode=true -p:R6SyntheticCrashTesting=true
        if ($LASTEXITCODE -ne 0) { throw "Crash-enabled Host build failed with exit code $LASTEXITCODE." }
    }
    if (-not (Test-Path -LiteralPath $hostDll -PathType Leaf)) { throw "Host assembly not found at $hostDll." }
    Initialize-R6SqliteEvidence

    $tempRoot = [IO.Path]::GetFullPath([IO.Path]::GetTempPath())
    foreach ($boundary in $Boundaries) {
        $port = 49330 + ($results.Count % 200)
        $runRoot = Join-Path $tempRoot ("4Commas-R6-Disposable-{0}-{1}" -f (Get-Date -Format 'yyyyMMddHHmmssfff'), $boundary)
        if (Test-Path -LiteralPath $runRoot) { throw "Disposable root unexpectedly exists: $runRoot" }
        [void](New-Item -ItemType Directory -Path $runRoot)
        $script:CreatedRoots.Add($runRoot)
        $process = $null
        $restart = $null
        try {
            $process = Start-R6DisposableHost -DataRoot $runRoot -Port $port -CrashAt $boundary `
                -LogPrefix (Join-Path $runRoot 'crash-run')
            [void](Wait-R6DisposableHost -Process $process -Port $port)
            $session = New-R6DisposableSession -Port $port
            $initialStatus = Get-R6Api -Port $port -Session $session -Path '/api/v1/recovery/status'
            Assert-R6Condition ($initialStatus.MutationsAllowed -eq $true) "Initial recovery status was not mutation-ready for $boundary."

            $botBody = @{
                name = "R6 process crash $boundary"
                symbol = 'BTCUSDT'
                initialPrice = '100'
                baseQuoteAmount = '100'
                averagingOrderCount = 0
                averagingMode = 'Position'
                sizingMethod = 'FixedOrderValue'
                priceDeviationPercent = $null
                priceDeviationMultiplier = $null
                volumeMultiplier = $null
                side = 'Long'
            } | ConvertTo-Json -Compress
            $bot = Invoke-R6ApiPost -Port $port -Session $session -Path '/api/v1/bots' -JsonBody $botBody

            try {
                Invoke-R6ApiPost -Port $port -Session $session `
                    -Path "/api/v1/bots/$($bot.id)/synthetic-activate" -JsonBody $null | Out-Null
            }
            catch { }
            $process.Refresh()
            if (-not $process.WaitForExit(20000)) {
                Stop-R6DisposableHost -Process $process
                throw "Crash point $boundary did not terminate the Host process."
            }
            $process.Refresh()
            Assert-R6Condition ($process.HasExited) "Host remained active after crash point $boundary."

            $markerFiles = @(Get-ChildItem -LiteralPath $runRoot -Filter ".4commas-r6-crash-$boundary-*.json" -File -ErrorAction SilentlyContinue)
            Assert-R6Condition ($markerFiles.Count -eq 1) "Expected one fixed-name crash marker for $boundary, observed $($markerFiles.Count)."
            $marker = Get-Content -LiteralPath $markerFiles[0].FullName -Raw | ConvertFrom-Json
            Assert-R6Condition ($marker.boundary -eq $boundary -and $marker.reached -eq $true) "Crash marker content did not match $boundary."
            $markerParent = [IO.Path]::GetFullPath((Split-Path -Parent $markerFiles[0].FullName))
            Assert-R6Condition ($markerParent -eq [IO.Path]::GetFullPath($runRoot)) "Crash marker escaped its disposable data root."

            $restart = Start-R6DisposableHost -DataRoot $runRoot -Port $port -CrashAt $null `
                -LogPrefix (Join-Path $runRoot 'restart-run')
            $restartHealth = Wait-R6DisposableHost -Process $restart -Port $port
            $session2 = New-R6DisposableSession -Port $port
            $status2 = Get-R6Api -Port $port -Session $session2 -Path '/api/v1/recovery/status'
            $deals = @(Get-R6CollectionItems (Get-R6Api -Port $port -Session $session2 -Path '/api/v1/deals'))
            $deal = @($deals | Where-Object { $_.botId -eq $bot.id }) | Select-Object -First 1
            Assert-R6Condition ($null -ne $deal) "Restart lost the original deal at $boundary."

            $unknownBoundary = $boundary -in @('after-w5-operation-prepared', 'after-dispatch-claim-unknown')
            $events = @(Get-R6CollectionItems (Get-R6Api -Port $port -Session $session2 -Path "/api/v1/financial/events?dealId=$($deal.id)"))
            $settlements = @(Get-R6CollectionItems (Get-R6Api -Port $port -Session $session2 -Path '/api/v1/financial/settlements') |
                Where-Object { $_.dealId -eq $deal.id })
            $operations = @(Get-R6CollectionItems (Get-R6Api -Port $port -Session $session2 -Path '/api/v1/recovery/operations'))
            $cEvidence = Get-R6CReservationEvidence -DataRoot $runRoot
            $coordinatorJournal = Get-R6CoordinatorEvidence -DataRoot $runRoot
            $coordinatorEvidence = Get-R6CoordinatorSnapshotEvidence -JournalEvidence $coordinatorJournal
            $activeReservationCount = @($cEvidence.reservations | Where-Object { $_.currentStatus -in @('HELD', 'UNKNOWN') }).Count
            $uniqueReservationIds = @($cEvidence.reservations | ForEach-Object { $_.reservationId } | Sort-Object -Unique)
            $uniqueCReceiptIds = @($cEvidence.reservations | ForEach-Object { $_.receiptId } | Sort-Object -Unique)
            Assert-R6Condition ($cEvidence.capacity.activeHolds -eq $activeReservationCount -and
                $cEvidence.capacity.reservedCount -eq $activeReservationCount) "C capacity and reservation-state totals disagree at $boundary."
            Assert-R6Condition ($uniqueReservationIds.Count -eq $cEvidence.reservations.Count -and
                $uniqueCReceiptIds.Count -eq $cEvidence.reservations.Count) "C contains duplicate reservation or receipt identities at $boundary."
            Assert-R6Condition ($coordinatorEvidence.complete -and $coordinatorEvidence.intents.Count -eq 1) `
                "Durable coordinator intent snapshot is missing or incomplete at $boundary."
            $coordinatorIntent = $coordinatorEvidence.intents[0]
            if ($cEvidence.reservations.Count -gt 0) {
                Assert-R6Condition ($coordinatorIntent.idempotencyKey -ceq $cEvidence.reservations[0].clientOrderId) `
                    "Coordinator idempotency key and C reservation identity diverged at $boundary."
            }

            if ($unknownBoundary) {
                Assert-R6Condition ($status2.MutationsAllowed -eq $false) "UNKNOWN boundary $boundary unexpectedly enabled activation."
                Assert-R6Condition ($status2.UnknownCount -ge 1) "UNKNOWN boundary $boundary was not visibly retained."
                Assert-R6Condition ($deal.state -eq 'SyntheticPending') "UNKNOWN boundary $boundary advanced the deal state."
                Assert-R6Condition (@($events).Count -eq 0) "UNKNOWN boundary $boundary produced financial events."
                Assert-R6Condition (@($settlements).Count -eq 0) "UNKNOWN boundary $boundary produced settlement."
                Assert-R6Condition ($coordinatorEvidence.fills.Count -eq 0 -and
                    [decimal]$coordinatorIntent.executedQuantity -eq 0 -and
                    [decimal]$coordinatorIntent.remainingQuantity -eq [decimal]$coordinatorIntent.requestedAmount -and
                    [decimal]$coordinatorEvidence.exposureQuantity -eq 0) `
                    "UNKNOWN boundary $boundary created a fill or changed exact coordinator exposure."
                if ($boundary -eq 'after-w5-operation-prepared') {
                    Assert-R6Condition ($cEvidence.reservations.Count -eq 0 -and $cEvidence.capacity.reservedCount -eq 0) `
                        'W5 Prepared recovery created a C reservation before its commit boundary.'
                }
                else {
                    Assert-R6Condition ($cEvidence.reservations.Count -eq 1 -and
                        $cEvidence.reservations[0].currentStatus -in @('HELD', 'UNKNOWN') -and
                        $cEvidence.capacity.reservedCount -eq 1) 'UNKNOWN recovery released or duplicated its original C reservation.'
                }
            }
            else {
                Assert-R6Condition ($restartHealth.status -eq 'local-host-ready') "Safe restart $boundary reported degraded health."
                Assert-R6Condition ($status2.MutationsAllowed -eq $true) "Safe restart $boundary left mutation gate closed."
                $expectedRecoveredCount = if ($boundary -eq 'after-deal-open-persisted') { 0 } else { 1 }
                Assert-R6Condition ($status2.RecoveredCount -eq $expectedRecoveredCount -and $status2.CompletedCount -eq 1) "Safe restart $boundary was not reported as recovered and completed."
                Assert-R6Condition ($deal.state -eq 'SyntheticOpen') "Safe restart $boundary did not complete the original deal."
                $eventIdentityList = @($events | ForEach-Object { [string]$_.eventIdentity } | Sort-Object -Unique)
                Assert-R6Condition ($events.Count -eq 6 -and $eventIdentityList.Count -eq 6) "Safe restart $boundary has duplicate or missing financial events. count=$($events.Count); identities=$($eventIdentityList -join ','); body=$(ConvertTo-Json -InputObject $events -Depth 8 -Compress)"
                Assert-R6Condition ($settlements.Count -eq 1) "Safe restart $boundary has duplicate or missing settlement."
                Assert-R6Condition ($coordinatorEvidence.fills.Count -eq 1 -and
                    [decimal]$coordinatorIntent.executedQuantity -eq [decimal]$coordinatorIntent.requestedAmount -and
                    [decimal]$coordinatorIntent.remainingQuantity -eq 0 -and
                    [decimal]$coordinatorEvidence.exposureQuantity -eq [decimal]$coordinatorIntent.requestedAmount -and
                    $coordinatorEvidence.exposureKnown) `
                    "Safe restart $boundary did not preserve the exact complete base-quantity fill."
                Assert-R6Condition ([decimal]$coordinatorEvidence.fills[0].quantity -eq [decimal]$coordinatorIntent.requestedAmount -and
                    $coordinatorEvidence.fills[0].orderTerminalAfterFill) "Safe restart $boundary has a mismatched fill identity, quantity, or terminal marker."
                Assert-R6Condition ($cEvidence.reservations.Count -eq 1 -and
                    $cEvidence.reservations[0].currentStatus -eq 'HELD' -and
                    $cEvidence.capacity.reservedCount -eq 1) "Safe restart $boundary duplicated, lost, or released its still-active C reservation."
            }

            $financialEventEvidence = @($events | Sort-Object eventIdentity | ForEach-Object {
                [pscustomobject][ordered]@{
                    recordId = $_.id
                    eventIdentity = $_.eventIdentity
                    source = $_.source
                    category = $_.category
                    dimension = $_.dimension
                    amountNumerator = $_.amountNumerator
                    amountDenominator = $_.amountDenominator
                    currency = $_.currency
                    payloadDigest = $_.payloadDigest
                    evidenceComplete = $_.evidenceComplete
                    attribution = $_.attribution
                }
            })
            $fillEvidence = @($financialEventEvidence | Where-Object { $_.source -eq 'Fills' -and $_.category -eq 'Fill' })
            if (-not $unknownBoundary) {
                Assert-R6Condition ($fillEvidence.Count -ge 1) "Safe recovery $boundary has no persisted fill identity and exact quantity."
            }
            $settlementEvidence = @($settlements | Sort-Object settlementIdentity,revision | ForEach-Object {
                [pscustomobject][ordered]@{
                    recordId = $_.id
                    settlementIdentity = $_.settlementIdentity
                    revision = $_.revision
                    dealId = $_.dealId
                    environment = $_.environment
                    receiptDigest = $_.receiptDigest
                    inputEventDigest = $_.inputEventDigest
                    coverageDigest = $_.coverageDigest
                    totalsJson = $_.totalsJson
                }
            })
            $operationEvidence = @($operations | Sort-Object operationId | ForEach-Object {
                [pscustomobject][ordered]@{
                    intentId = $_.intentId
                    operationId = $_.operationId
                    state = $_.state
                    intentVersion = $_.intentVersion
                    requestDigest = $_.requestDigest
                    accountScope = $_.accountScope
                    executionScope = $_.executionScope
                    hasBoundReceipt = $_.hasBoundReceipt
                    recoveryState = $_.recoveryState
                }
            })

            # A second full process restart proves repeated recovery is stable.
            Stop-R6DisposableHost -Process $restart
            $restart = Start-R6DisposableHost -DataRoot $runRoot -Port $port -CrashAt $null `
                -LogPrefix (Join-Path $runRoot 'second-restart')
            [void](Wait-R6DisposableHost -Process $restart -Port $port)
            $session3 = New-R6DisposableSession -Port $port
            $status3 = Get-R6Api -Port $port -Session $session3 -Path '/api/v1/recovery/status'
            $events3 = @(Get-R6CollectionItems (Get-R6Api -Port $port -Session $session3 -Path "/api/v1/financial/events?dealId=$($deal.id)"))
            $settlements3 = @(Get-R6CollectionItems (Get-R6Api -Port $port -Session $session3 -Path '/api/v1/financial/settlements') |
                Where-Object { $_.dealId -eq $deal.id })
            $cEvidence3 = Get-R6CReservationEvidence -DataRoot $runRoot
            $coordinatorJournal3 = Get-R6CoordinatorEvidence -DataRoot $runRoot
            $coordinatorEvidence3 = Get-R6CoordinatorSnapshotEvidence -JournalEvidence $coordinatorJournal3
            $cEvidenceJson = ConvertTo-Json -InputObject $cEvidence -Depth 16 -Compress
            $cEvidenceJson3 = ConvertTo-Json -InputObject $cEvidence3 -Depth 16 -Compress
            Assert-R6Condition ($cEvidenceJson -ceq $cEvidenceJson3) "Second restart changed C reservation identities, exact amounts, receipts, or capacity totals at $boundary."
            $coordinatorEvidenceJson = ConvertTo-Json -InputObject $coordinatorEvidence -Depth 16 -Compress
            $coordinatorEvidenceJson3 = ConvertTo-Json -InputObject $coordinatorEvidence3 -Depth 16 -Compress
            Assert-R6Condition ($coordinatorEvidenceJson -ceq $coordinatorEvidenceJson3) "Second restart changed coordinator intent, idempotency, acknowledgement, fill identity, exact quantity, or exposure at $boundary."
            if ($unknownBoundary) {
                Assert-R6Condition ($status3.MutationsAllowed -eq $false -and $status3.UnknownCount -ge 1) "Second restart retried UNKNOWN at $boundary."
                Assert-R6Condition ($events3.Count -eq 0 -and $settlements3.Count -eq 0) "Second restart created financial effects for UNKNOWN at $boundary."
            }
            else {
                Assert-R6Condition ($status3.MutationsAllowed -eq $true -and $status3.RecoveredCount -eq 0 -and $status3.CompletedCount -eq 1) "Second restart changed completed classification at $boundary."
                Assert-R6Condition ($events3.Count -eq 6 -and $settlements3.Count -eq 1) "Second restart duplicated B06 financial effects at $boundary."
                $eventDigests = @($events | Sort-Object eventIdentity | ForEach-Object { "$($_.id)|$($_.eventIdentity)|$($_.source)|$($_.category)|$($_.dimension)|$($_.amountNumerator)|$($_.amountDenominator)|$($_.currency)|$($_.payloadDigest)|$($_.evidenceComplete)|$($_.attribution)" }) -join ';'
                $eventDigests3 = @($events3 | Sort-Object eventIdentity | ForEach-Object { "$($_.id)|$($_.eventIdentity)|$($_.source)|$($_.category)|$($_.dimension)|$($_.amountNumerator)|$($_.amountDenominator)|$($_.currency)|$($_.payloadDigest)|$($_.evidenceComplete)|$($_.attribution)" }) -join ';'
                Assert-R6Condition ($eventDigests -ceq $eventDigests3) "Second restart changed financial identities or amounts at $boundary."
                Assert-R6Condition ($settlements[0].receiptDigest -ceq $settlements3[0].receiptDigest) "Second restart changed settlement receipt at $boundary."
                $settlementEvidenceJson = ConvertTo-Json -InputObject $settlementEvidence -Depth 12 -Compress
                $settlementsEvidence3 = @($settlements3 | Sort-Object settlementIdentity,revision | ForEach-Object {
                    [pscustomobject][ordered]@{
                        recordId = $_.id
                        settlementIdentity = $_.settlementIdentity
                        revision = $_.revision
                        dealId = $_.dealId
                        environment = $_.environment
                        receiptDigest = $_.receiptDigest
                        inputEventDigest = $_.inputEventDigest
                        coverageDigest = $_.coverageDigest
                        totalsJson = $_.totalsJson
                    }
                })
                $settlementEvidenceJson3 = ConvertTo-Json -InputObject $settlementsEvidence3 -Depth 12 -Compress
                Assert-R6Condition ($settlementEvidenceJson -ceq $settlementEvidenceJson3) "Second restart changed the settlement identity, coverage, totals, or digest at $boundary."
            }

            $results.Add([pscustomobject]@{
                boundary = $boundary
                processTerminationObserved = $process.HasExited
                restartHealth = $restartHealth.status
                recoveryState = $status2.State
                recoveredCount = $status2.RecoveredCount
                completedCount = $status2.CompletedCount
                unknownCount = $status2.UnknownCount
                dealId = $deal.id
                financialEventCount = @($events).Count
                settlementCount = @($settlements).Count
                durableOperations = $operationEvidence
                coordinatorJournal = $coordinatorEvidence
                financialEvents = $financialEventEvidence
                fillEvidence = $fillEvidence
                settlementReceipts = $settlementEvidence
                cReservationState = $cEvidence
                cReservationStateStableAcrossRepeatedRestart = $true
                marker = $markerFiles[0].Name
                result = if ($unknownBoundary) { 'PASS_UNKNOWN_HELD' } elseif ($expectedRecoveredCount -eq 0) { 'PASS_ALREADY_COMPLETED' } else { 'PASS_AUTO_RECOVERED_IDEMPOTENTLY' }
            })
            Stop-R6DisposableHost -Process $restart
            $restart = $null
            $session.Client.Dispose()
            $session2.Client.Dispose()
            $session3.Client.Dispose()
        }
        finally {
            Stop-R6DisposableHost -Process $process
            Stop-R6DisposableHost -Process $restart
        }
    }

    # The standard Release assembly remains inert even when crash-test environment values are present.
    $releaseHostDll = Join-Path $sourceRoot 'src\FourCommas.Host\bin\Release\net10.0\FourCommas.Host.dll'
    if (-not (Test-Path -LiteralPath $releaseHostDll -PathType Leaf)) { throw "Default Release Host assembly not found at $releaseHostDll." }
    $defaultRoot = Join-Path $tempRoot ("4Commas-R6-Disposable-DefaultBuild-{0}" -f [Guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $defaultRoot)
    $script:CreatedRoots.Add($defaultRoot)
    $defaultHost = $null
    $defaultSession = $null
    try {
        $defaultHost = Start-R6DisposableHost -DataRoot $defaultRoot -Port 49630 -CrashAt 'after-deal-persisted' `
            -LogPrefix (Join-Path $defaultRoot 'default-build') -HostAssembly $releaseHostDll
        [void](Wait-R6DisposableHost -Process $defaultHost -Port 49630)
        $defaultSession = New-R6DisposableSession -Port 49630
        $defaultBot = New-R6TestBot -Port 49630 -Session $defaultSession -Name 'R6 crash seam default-off check'
        Invoke-R6ApiPost -Port 49630 -Session $defaultSession `
            -Path "/api/v1/bots/$($defaultBot.id)/synthetic-activate" -JsonBody $null | Out-Null
        $defaultHost.Refresh()
        Assert-R6Condition (-not $defaultHost.HasExited) 'Default Release Host honored crash injection environment values.'
        $defaultMarkers = @(Get-ChildItem -LiteralPath $defaultRoot -Filter '.4commas-r6-crash-*.json' -File -ErrorAction SilentlyContinue)
        Assert-R6Condition ($defaultMarkers.Count -eq 0) 'Default Release Host created a crash marker.'
        $defaultDeals = @(Get-R6CollectionItems (Get-R6Api -Port 49630 -Session $defaultSession -Path '/api/v1/deals'))
        $defaultDeal = $defaultDeals | Where-Object { $_.botId -eq $defaultBot.id } | Select-Object -First 1
        Assert-R6Condition ($null -ne $defaultDeal -and $defaultDeal.state -eq 'SyntheticOpen') 'Default Release Host did not finish its local synthetic activation.'
        $securityResults.Add([pscustomobject]@{
            case = 'default-release-build-ignores-crash-environment'
            hostSurvivedRequest = $true
            markerCount = 0
            result = 'PASS_CRASH_SEAM_DISABLED_BY_DEFAULT'
        })
    }
    finally {
        Stop-R6DisposableHost -Process $defaultHost
        if ($null -ne $defaultSession) { $defaultSession.Client.Dispose() }
    }

    # FILE_CREATE against the fixed marker path must preserve a pre-existing file.
    $collisionRoot = Join-Path $tempRoot ("4Commas-R6-Disposable-MarkerCollision-{0}" -f [Guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $collisionRoot)
    $script:CreatedRoots.Add($collisionRoot)
    $collisionHost = $null
    $collisionSession = $null
    try {
        $collisionHost = Start-R6DisposableHost -DataRoot $collisionRoot -Port 49631 -CrashAt 'after-deal-persisted' `
            -LogPrefix (Join-Path $collisionRoot 'marker-collision')
        [void](Wait-R6DisposableHost -Process $collisionHost -Port 49631)
        $collisionSession = New-R6DisposableSession -Port 49631
        $collisionBot = New-R6TestBot -Port 49631 -Session $collisionSession -Name 'R6 marker collision check'
        $collisionName = ".4commas-r6-crash-after-deal-persisted-$($collisionHost.Id).json"
        $collisionPath = Join-Path $collisionRoot $collisionName
        $sentinel = '{"preserve":"pre-existing-marker"}'
        [IO.File]::WriteAllText($collisionPath, $sentinel, [Text.UTF8Encoding]::new($false))
        try {
            Invoke-R6ApiPost -Port 49631 -Session $collisionSession `
                -Path "/api/v1/bots/$($collisionBot.id)/synthetic-activate" -JsonBody $null | Out-Null
        }
        catch { }
        $collisionHost.Refresh()
        Assert-R6Condition (-not $collisionHost.HasExited) 'Pre-existing marker collision terminated the Host.'
        Assert-R6Condition ([IO.File]::ReadAllText($collisionPath) -ceq $sentinel) 'Crash-marker creation replaced a pre-existing file.'
        $collisionMarkers = @(Get-ChildItem -LiteralPath $collisionRoot -Filter '.4commas-r6-crash-*.json' -File -ErrorAction SilentlyContinue)
        Assert-R6Condition ($collisionMarkers.Count -eq 1 -and $collisionMarkers[0].Name -eq $collisionName) 'Crash-marker collision created an unexpected file.'
        $securityResults.Add([pscustomobject]@{
            case = 'pre-existing-marker-is-not-replaced'
            hostSurvivedRequest = $true
            markerCount = 1
            sentinelPreserved = $true
            result = 'PASS_CREATE_NEW_COLLISION'
        })
    }
    finally {
        Stop-R6DisposableHost -Process $collisionHost
        if ($null -ne $collisionSession) { $collisionSession.Client.Dispose() }
    }

    # Absolute roots outside the disposable naming contract and traversal inputs are rejected.
    $absoluteRoot = Join-Path $tempRoot ("R6-Unauthorized-Absolute-{0}" -f [Guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $absoluteRoot)
    $script:CreatedRoots.Add($absoluteRoot)
    Invoke-R6RejectedMarkerRootScenario -Name 'absolute-root-outside-disposable-contract' `
        -DataRoot $absoluteRoot -MarkerScanRoot $absoluteRoot -Port 49632

    $traversalParent = Join-Path $tempRoot ("4Commas-R6-Disposable-TraversalParent-{0}" -f [Guid]::NewGuid().ToString('N'))
    $traversalTarget = Join-Path $tempRoot ("R6-Unauthorized-Traversal-{0}" -f [Guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $traversalParent)
    [void](New-Item -ItemType Directory -Path $traversalTarget)
    $script:CreatedRoots.Add($traversalParent)
    $script:CreatedRoots.Add($traversalTarget)
    $traversalInput = $traversalParent + '\..\' + [IO.Path]::GetFileName($traversalTarget)
    Assert-R6Condition ([IO.Path]::GetFullPath($traversalInput) -eq [IO.Path]::GetFullPath($traversalTarget)) 'Traversal test path did not resolve to its controlled temp target.'
    Invoke-R6RejectedMarkerRootScenario -Name 'path-traversal-root' `
        -DataRoot $traversalInput -MarkerScanRoot $traversalTarget -Port 49633

    # A junction at the configured root is refused before a marker can follow it.
    $junctionTarget = Join-Path $tempRoot ("4Commas-R6-Disposable-JunctionTarget-{0}" -f [Guid]::NewGuid().ToString('N'))
    $junctionRoot = Join-Path $tempRoot ("4Commas-R6-Disposable-Junction-{0}" -f [Guid]::NewGuid().ToString('N'))
    [void](New-Item -ItemType Directory -Path $junctionTarget)
    $script:CreatedRoots.Add($junctionTarget)
    [void](New-Item -ItemType Junction -Path $junctionRoot -Target $junctionTarget)
    try {
        Invoke-R6RejectedMarkerRootScenario -Name 'junction-root' `
            -DataRoot $junctionRoot -MarkerScanRoot $junctionTarget -Port 49634
    }
    finally {
        $junctionItem = Get-Item -LiteralPath $junctionRoot -Force -ErrorAction SilentlyContinue
        if ($null -ne $junctionItem -and
            ($junctionItem.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 -and
            $junctionItem.Name.StartsWith('4Commas-R6-Disposable-Junction-', [StringComparison]::OrdinalIgnoreCase)) {
            [IO.Directory]::Delete([IO.Path]::GetFullPath($junctionItem.FullName))
        }
    }

    if (-not $EvidencePath) {
        $EvidencePath = Join-Path $sourceRoot 'evidence\R6_ProcessCrashMatrix.json'
    }
    $evidenceDirectory = Split-Path -Parent $EvidencePath
    [void](New-Item -ItemType Directory -Force -Path $evidenceDirectory)
    [pscustomobject]@{
        suite = 'R6 real Host process crash and restart matrix'
        executedAtUtc = [DateTimeOffset]::UtcNow.ToString('O')
        sdk = (& $dotnetPath --version)
        crashEnabledBuild = 'PASS'
        scenarios = $results
        markerSecurity = $securityResults
        totals = @{
            scenarios = $results.Count
            automaticallyRecovered = @($results | Where-Object result -eq 'PASS_AUTO_RECOVERED_IDEMPOTENTLY').Count
            unknownSafelyHeld = @($results | Where-Object result -eq 'PASS_UNKNOWN_HELD').Count
            alreadyCompletedBeforeRestart = @($results | Where-Object result -eq 'PASS_ALREADY_COMPLETED').Count
            markerSecurityChecks = $securityResults.Count
            failed = 0
        }
    } | ConvertTo-Json -Depth 10 | Set-Content -LiteralPath $EvidencePath -Encoding utf8
    Write-Output "PASS $($results.Count) real-process recovery scenarios. Evidence: $EvidencePath"
    Get-Content -LiteralPath $EvidencePath -Raw
}
finally {
    if (-not $KeepData) {
        foreach ($root in $script:CreatedRoots) {
            $fullRoot = [IO.Path]::GetFullPath($root)
            $fullTemp = [IO.Path]::GetFullPath([IO.Path]::GetTempPath()).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
            $leaf = [IO.Path]::GetFileName($fullRoot)
            $parent = [IO.Path]::GetDirectoryName($fullRoot).TrimEnd([IO.Path]::DirectorySeparatorChar, [IO.Path]::AltDirectorySeparatorChar)
            $ownedTestRoot = $leaf.StartsWith('4Commas-R6-Disposable-', [StringComparison]::OrdinalIgnoreCase) -or
                $leaf.StartsWith('R6-Unauthorized-', [StringComparison]::OrdinalIgnoreCase)
            if ($ownedTestRoot -and
                [string]::Equals($parent, $fullTemp, [StringComparison]::OrdinalIgnoreCase) -and
                (Test-Path -LiteralPath $fullRoot)) {
                $attributes = [IO.File]::GetAttributes($fullRoot)
                $childReparsePoints = @(Get-ChildItem -LiteralPath $fullRoot -Force -Recurse -ErrorAction Stop |
                    Where-Object { ($_.Attributes -band [IO.FileAttributes]::ReparsePoint) -ne 0 })
                if (($attributes -band [IO.FileAttributes]::ReparsePoint) -eq 0 -and $childReparsePoints.Count -eq 0) {
                    Remove-Item -LiteralPath $fullRoot -Recurse -Force
                }
            }
        }
    }
}
