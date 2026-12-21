#Requires -Version 7.0
# Build real packages on Windows. Linux consumes the same packages and module via -InputBundle.
[CmdletBinding(DefaultParameterSetName = 'Pack')]
param(
    [Parameter(ParameterSetName = 'Pack')][string]$OutputBundle,
    [Parameter(ParameterSetName = 'Consume', Mandatory)][string]$InputBundle,
    [switch]$PortableOnly
)
$ErrorActionPreference = 'Stop'
$root = (Resolve-Path "$PSScriptRoot/../..").Path
$fixtures = "$PSScriptRoot/package-boundaries"
$work = Join-Path ([IO.Path]::GetTempPath()) ("axinyp-boundary-" + [guid]::NewGuid().ToString('N'))
$feed = "$work/feed"
$core = 'Axinyp.AppFramework'
$contracts = "$core.Abstractions"
$wpf = "$core.Wpf"

function Invoke-Dotnet {
    & dotnet @args
    if ($LASTEXITCODE -ne 0) { throw "dotnet $args failed ($LASTEXITCODE)" }
}

# Separate project directories prevent reuse of assets, generated sources or runtimeconfig.
function Build-Probe($name, $fixture, $properties) {
    $dir = "$work/$name"
    New-Item -ItemType Directory $dir | Out-Null
    Copy-Item "$fixtures/$fixture/*.cs", "$fixtures/$fixture/*.csproj" $dir
    Invoke-Dotnet build $dir -c Release --configfile "$work/NuGet.Config" --packages "$work/cache" `
        "-p:ProbeVersion=$version" @properties
}

function Test-Consumer($package, $tfm) {
    $name = "$package-$tfm"
    Write-Host "Checking $name"
    Build-Probe $name Consumer @("-p:ProbeFramework=$tfm", "-p:PackageUnderTest=$package")
    $dir = "$work/$name"
    $bin = "$dir/bin/Release/$tfm"
    $assets = Get-Content "$dir/obj/project.assets.json" -Raw | ConvertFrom-Json -AsHashtable
    $direct = @($assets.project.frameworks.Values)[0]
    if ($direct.dependencies.Count -ne 1 -or !$direct.dependencies.Contains($package) -or
        $direct.frameworkReferences.Contains('Microsoft.WindowsDesktop.App.WPF') -ne ($package -eq $wpf)) {
        throw "Unexpected direct package or desktop reference in $name"
    }
    $target = @($assets.targets.Values)[0]
    $desktop = $tfm -eq 'net11.0-windows'
    $expected = @($contracts)
    if ($package -ne $contracts) { $expected += $core }
    if ($package -eq $wpf) { $expected += $wpf }
    $selected = @($target.Keys -like 'Axinyp.AppFramework*')
    if ($selected.Count -ne $expected.Count) { throw "Unexpected graph: $selected" }
    foreach ($id in $expected) {
        $entry = $target["$id/$version"]
        $assetTfm = if ($desktop -and $id -ne $core) { 'net11.0-windows7.0' } else { 'net11.0' }
        $asset = "lib/$assetTfm/$id.dll"
        if ($entry.type -ne 'package' -or $entry.compile.Keys -notcontains $asset -or $entry.runtime.Keys -notcontains $asset) {
            throw "Expected $id/$version compile and runtime asset $asset in $name"
        }
        $lower = $id.ToLowerInvariant()
        $restored = "$work/cache/$lower/$version/$lower.$version.nupkg"
        if ((Get-FileHash $restored).Hash -ne (Get-FileHash "$feed/$id.$version.nupkg").Hash) {
            throw "Package differs from local feed: $id"
        }
    }
    $options = (Get-Content "$bin/Consumer.runtimeconfig.json" -Raw | ConvertFrom-Json).runtimeOptions
    $frameworks = @($options.framework.name; $options.frameworks.name) | Where-Object { $_ }
    if (@($frameworks).Count -ne (1 + [int]$desktop) -or $frameworks -notcontains 'Microsoft.NETCore.App' -or ($frameworks -contains 'Microsoft.WindowsDesktop.App') -ne $desktop) {
        throw "Unexpected runtime frameworks for ${name}: $frameworks"
    }
    if ($package -ne $contracts -and (Get-FileHash "$bin/SharedModule.dll").Hash -ne $moduleHash) {
        throw "Shared module changed in $name"
    }
    Invoke-Dotnet "$bin/Consumer.dll"
    Write-Host "PASS $name | $frameworks | $selected"
}

if (!$InputBundle -and !$IsWindows) { throw 'Use -InputBundle with packages built on Windows.' }
Write-Host "Isolated verification directory: $work"
New-Item -ItemType Directory $feed | Out-Null
# Only a compile check. Never load this assembly or put it in the package feed.
Invoke-Dotnet build "$fixtures/PortableContracts" -c Release --artifacts-path "$work/contracts"
Copy-Item "$fixtures/NuGet.Config" $work
if ($InputBundle) {
    Copy-Item "$InputBundle/*.nupkg", "$InputBundle/SharedModule.dll", "$InputBundle/version.txt" $feed
    $version = (Get-Content "$feed/version.txt" -Raw).Trim()
    if ($version -notmatch '^1\.0\.0-boundary\.g[0-9a-f]{32}$') { throw 'Invalid boundary package version' }
} else {
    $version = '1.0.0-boundary.g' + [guid]::NewGuid().ToString('N')
    Set-Content "$feed/version.txt" $version
    foreach ($id in $contracts, $core, $wpf) {
        Invoke-Dotnet pack "$root/src/$id" -c Release --artifacts-path "$work/build" `
            -o "$work/packages" "-p:Version=$version"
        Copy-Item "$work/packages/$id.$version.nupkg" $feed
    }
    Build-Probe SharedModule SharedModule @()
    Copy-Item "$work/SharedModule/bin/Release/net11.0/SharedModule.dll" $feed
}
$moduleHash = (Get-FileHash "$feed/SharedModule.dll").Hash
Write-Host "SharedModule SHA-256: $moduleHash"
Test-Consumer $contracts net11.0
Test-Consumer $core net11.0
if ($IsWindows -and !$PortableOnly) {
    Test-Consumer $contracts net11.0-windows
    Test-Consumer $core net11.0-windows
    Test-Consumer $wpf net11.0-windows
}
if ($OutputBundle) {
    New-Item -ItemType Directory $OutputBundle | Out-Null
    Copy-Item "$feed/*" $OutputBundle
}

# Retain failed runs for diagnosis. Only remove the unique, successfully verified temp directory.
$resolved = (Resolve-Path -LiteralPath $work).Path
if ((Split-Path $resolved) -eq (Resolve-Path ([IO.Path]::GetTempPath())).Path.TrimEnd('\', '/') -and
    (Split-Path $resolved -Leaf) -match '^axinyp-boundary-[0-9a-f]{32}$') {
    Remove-Item -LiteralPath $resolved -Recurse -Force
}
