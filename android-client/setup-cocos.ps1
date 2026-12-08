$ErrorActionPreference = 'Stop'
$engine = Join-Path $PSScriptRoot 'third_party/cocos2d-x'
$revision = 'e3438ed3fd10a304b7ca2cd3dad9b29fead818d2'
$dependencyHash = '721C0588F10C7E445D4B4103EFCF3869203FFFA9BF7836DEB3C6BB51B2F8A764'

if (-not (Test-Path -LiteralPath $engine)) {
    git clone --depth 1 --branch cocos2d-x-4.0 https://github.com/cocos2d/cocos2d-x.git $engine
    if ($LASTEXITCODE -ne 0) { throw 'Could not fetch Cocos2d-x.' }
}
$installed = git -C $engine rev-parse HEAD
if ($LASTEXITCODE -ne 0 -or $installed -ne $revision) { throw "Unexpected Cocos2d-x revision at $engine" }

$external = Join-Path $engine 'external'
$marker = Join-Path $external '.avatarstar-deps-sha256'
if ((Test-Path -LiteralPath $marker) -and (Get-Content -LiteralPath $marker -Raw).Trim() -eq $dependencyHash) { return }
$archive = [System.IO.Path]::GetTempFileName()
try {
    curl.exe -fL --retry 3 -o $archive https://codeload.github.com/cocos2d/cocos2d-x-3rd-party-libs-bin/zip/refs/tags/metal-support-22
    if ($LASTEXITCODE -ne 0) { throw 'Could not fetch the Cocos2d-x dependencies.' }
    if ((Get-FileHash -LiteralPath $archive -Algorithm SHA256).Hash -ne $dependencyHash) {
        throw 'Unexpected Cocos2d-x dependency checksum.'
    }
    tar.exe -xf $archive -C $external --strip-components=1 --exclude '*/fbx-conv/*'
    if ($LASTEXITCODE -ne 0) { throw 'Could not unpack the Cocos2d-x dependencies.' }
    Set-Content -LiteralPath $marker -Value $dependencyHash
} finally {
    Remove-Item -LiteralPath $archive
}
