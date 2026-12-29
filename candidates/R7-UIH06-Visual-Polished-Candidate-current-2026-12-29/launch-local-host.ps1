param(
    [string]$LocalDataRoot,
    [switch]$EnableSyntheticWorkflow,
    [ValidateRange(0, 65535)][int]$Port = 0
)
$ErrorActionPreference = 'Stop'

$candidatePublish = Join-Path $PSScriptRoot 'artifacts\publish\FourCommas.Host.dll'
$packageRoot = Split-Path -Parent $PSScriptRoot
$packagedHost = Join-Path $packageRoot 'execution\FourCommas.Host.dll'
$hostAssembly = if (Test-Path -LiteralPath $candidatePublish -PathType Leaf) {
    $candidatePublish
} elseif (Test-Path -LiteralPath $packagedHost -PathType Leaf) {
    $packagedHost
} else {
    throw 'Published Host is missing. Build and publish this isolated candidate first.'
}

$dotnetCommand = Get-Command dotnet.exe -ErrorAction SilentlyContinue
$dotnetPath = if ($null -ne $dotnetCommand) {
    $dotnetCommand.Source
} else {
    Join-Path (Split-Path -Parent $PSScriptRoot) '_tools\dotnet-10.0.404\dotnet.exe'
}
if (-not (Test-Path -LiteralPath $dotnetPath -PathType Leaf)) {
    throw 'Install the .NET 10 ASP.NET Core runtime and add dotnet.exe to PATH.'
}
$runtimeList = & $dotnetPath --list-runtimes
if ($LASTEXITCODE -ne 0 -or -not ($runtimeList | Where-Object { $_ -match '^Microsoft\.AspNetCore\.App 10\.' })) {
    throw 'A .NET 10 ASP.NET Core shared runtime is required.'
}

$env:ASPNETCORE_ENVIRONMENT = 'Development'
$arguments = @($hostAssembly)
if ($EnableSyntheticWorkflow) {
    if ([string]::IsNullOrWhiteSpace($LocalDataRoot)) {
        throw 'Pass -LocalDataRoot with a separate disposable directory before enabling the synthetic workflow.'
    }
    $resolvedDataRoot = [System.IO.Path]::GetFullPath($LocalDataRoot)
    $defaultDataRoot = [System.IO.Path]::GetFullPath([System.IO.Path]::Combine(
        [Environment]::GetFolderPath([Environment+SpecialFolder]::LocalApplicationData), '4COMMAS'))
    if ([string]::Equals($resolvedDataRoot, $defaultDataRoot, [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a separate disposable LocalDataRoot for a synthetic test instance.'
    }
    $candidateRoot = [System.IO.Path]::GetFullPath($PSScriptRoot)
    if ([string]::Equals($resolvedDataRoot, $candidateRoot, [System.StringComparison]::OrdinalIgnoreCase) -or
        $resolvedDataRoot.StartsWith($candidateRoot + [System.IO.Path]::DirectorySeparatorChar,
            [System.StringComparison]::OrdinalIgnoreCase)) {
        throw 'Choose a disposable data directory outside the source candidate.'
    }
    $null = [System.IO.Directory]::CreateDirectory($resolvedDataRoot)
    $arguments += "--OfflineBcd:Enabled=true", "--LocalDataRoot=$resolvedDataRoot"
} elseif (-not [string]::IsNullOrWhiteSpace($LocalDataRoot)) {
    $resolvedDataRoot = [System.IO.Path]::GetFullPath($LocalDataRoot)
    $null = [System.IO.Directory]::CreateDirectory($resolvedDataRoot)
    $arguments += "--LocalDataRoot=$resolvedDataRoot"
}
if ($Port -gt 0) { $arguments += "--LocalHost:Port=$Port" }

Set-Location (Split-Path -Parent $hostAssembly)
& $dotnetPath @arguments
exit $LASTEXITCODE
