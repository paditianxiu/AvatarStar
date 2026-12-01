param([Parameter(Mandatory=$true)][string]$BuildDirectory)
$ErrorActionPreference='Stop'
$build=(Resolve-Path -LiteralPath $BuildDirectory).Path
$report=Get-Content -LiteralPath (Join-Path $build 'pack-verification.json') -Raw | ConvertFrom-Json
$native=@(Get-Content -LiteralPath (Join-Path $build 'native-pde-verification.json') -Raw | ConvertFrom-Json)
if ($native.Count -ne 2 -or ($native.files | Measure-Object -Sum).Sum -ne $report.files) { throw 'Native PDE verification inventory differs' }
if ($report.repairCaches -le 0) { throw 'Empty character repair inventory' }
$archiveNames=@('AvatarStar.pde','AvatarStar_actors.pde')
$replacements=if ($report.replacements) { @($report.replacements) } else { $archiveNames }
if (@($replacements).Count -eq 0 -or @($replacements | Where-Object { $_ -notin $archiveNames }).Count -ne 0) { throw 'Invalid replacement inventory' }
$game='C:\Game\AvatarStar'
if (Get-Process -Name client -ErrorAction SilentlyContinue) { throw 'Client is running; exit before replacing the resource archives' }
$stamp=Get-Date -Format 'yyyyMMdd-HHmmss'
$packages=@()
foreach ($item in $report.archives) {
    if ($item.name -notin @('AvatarStar.pde','AvatarStar_actors.pde')) { throw 'Unexpected archive name' }
    $destination=Join-Path $game $item.name
    $replace=$item.name -in $replacements
    $source=if ($replace) { Join-Path $build $item.name } else { $destination }
    $before=@($report.installed | Where-Object { $_.name -eq $item.name })
    if ($before.Count -ne 1 -or (Get-FileHash -LiteralPath $destination -Algorithm SHA256).Hash -ne $before[0].sha256) { throw "Installed archive changed since the build: $destination" }
    if ($item.bytes -ge 2147483648 -or (Get-Item -LiteralPath $source).Length -ne $item.bytes) { throw 'Archive exceeds native seek limit or size changed' }
    if ((Get-FileHash -LiteralPath $source -Algorithm SHA256).Hash -ne $item.sha256) { throw "Candidate hash differs: $source" }
    if (-not $replace) { continue }
    $lock=[IO.File]::Open($destination,[IO.FileMode]::Open,[IO.FileAccess]::ReadWrite,[IO.FileShare]::None)
    $lock.Dispose()
    $pending="$destination.rig-repair-$stamp.pending"
    $backup="$destination.before-character-rig-$stamp.bak"
    if ((Test-Path -LiteralPath $pending) -or (Test-Path -LiteralPath $backup)) { throw 'Deployment path already exists' }
    $packages+= [pscustomobject]@{name=$item.name;source=$source;destination=$destination;pending=$pending;backup=$backup;sha256=$item.sha256;previousSha256=$before[0].sha256;bytes=$item.bytes;replaced=$false}
}
if ($packages.Count -ne @($replacements).Count) { throw 'Replacement inventory differs' }
$recordPath=Join-Path $build 'deployment.json'
$record=[ordered]@{startedAt=[DateTime]::UtcNow.ToString('o');status='preparing';packages=$packages;files=$report.files;repairCaches=$report.repairCaches;native=$native;clientVerification='Pending client restart and visual confirmation'}
try {
    foreach ($package in $packages) {
        Copy-Item -LiteralPath $package.source -Destination $package.pending
        if ((Get-FileHash -LiteralPath $package.pending -Algorithm SHA256).Hash -ne $package.sha256) { throw 'Pending copy hash differs' }
    }
    if (Get-Process -Name client -ErrorAction SilentlyContinue) { throw 'Client started during deployment preparation' }
    $record.status='replacing'
    $record | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $recordPath -Encoding UTF8
    foreach ($package in @($packages | Sort-Object { if ($_.name -eq 'AvatarStar_actors.pde') { 0 } else { 1 } })) {
        [IO.File]::Replace($package.pending,$package.destination,$package.backup)
        $package.replaced=$true
        if ((Get-FileHash -LiteralPath $package.destination -Algorithm SHA256).Hash -ne $package.sha256) { throw 'Installed candidate hash differs' }
        if ((Get-FileHash -LiteralPath $package.backup -Algorithm SHA256).Hash -ne $package.previousSha256) { throw 'Archive backup hash differs' }
    }
    $record.status='deployed'
    $record.deployedAt=[DateTime]::UtcNow.ToString('o')
} catch {
    $failure=$_
    $record.status='failed'
    $record.error=$failure.ToString()
    foreach ($package in $packages | Where-Object { $_.replaced }) {
        $rollback="$($package.destination).rig-rollback-$stamp.pending"
        Copy-Item -LiteralPath $package.backup -Destination $rollback
        [IO.File]::Replace($rollback,$package.destination,$null)
        if ((Get-FileHash -LiteralPath $package.destination -Algorithm SHA256).Hash -ne $package.previousSha256) { throw 'Rollback hash differs' }
    }
    $record.status='rolled-back'
    $record | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $recordPath -Encoding UTF8
    throw $failure
}
$record | ConvertTo-Json -Depth 8 | Set-Content -LiteralPath $recordPath -Encoding UTF8
$packages | Select-Object destination,bytes,sha256,backup | ConvertTo-Json
