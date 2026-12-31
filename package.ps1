param([string]$Iscc = 'ISCC.exe', [switch]$Beta)
$ErrorActionPreference = 'Stop'
$compiler = (Get-Command $Iscc -CommandType Application -ErrorAction Stop | Select-Object -First 1).Source
$cache = Join-Path $PSScriptRoot 'build\dependencies'
$build = Join-Path $PSScriptRoot 'build'
$release = Join-Path $build 'release'
if ($Beta) {
    $build = Join-Path $build 'beta'
    $release = Join-Path $PSScriptRoot 'build\release-beta'
}
New-Item -ItemType Directory -Path $cache,$release -Force | Out-Null

function Get-VerifiedDependency([string]$Name, [string]$Uri, [string]$Sha256) {
    $target = Join-Path $cache $Name
    if (!(Test-Path -LiteralPath $target -PathType Leaf)) {
        $temp = Join-Path $cache ([guid]::NewGuid().ToString() + '.tmp')
        try {
            Invoke-WebRequest -Uri $Uri -UseBasicParsing -OutFile $temp -TimeoutSec 120
            if ((Get-FileHash -LiteralPath $temp -Algorithm SHA256).Hash -ne $Sha256) {
                throw "Invalid SHA-256 for $Name"
            }
            Move-Item -LiteralPath $temp -Destination $target
        }
        finally { if (Test-Path -LiteralPath $temp) { Remove-Item -LiteralPath $temp } }
    }
    if ((Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne $Sha256) {
        throw "Unexpected cached file: $target"
    }
}

& (Join-Path $PSScriptRoot 'build.ps1') -Test -Beta:$Beta
Get-VerifiedDependency 'ClickSyncMouseTester.exe' 'https://github.com/Nuitfanee/ClickSyncMouseTester/releases/download/v0.8.1/ClickSyncMouseTester-v0.8.1-win-x64.exe' '1A9319C8EB46222C2DB622D50348B4CDFB25BD7BE51E9159649C564D11A9A8F8'
Get-VerifiedDependency 'ChineseSimplified.isl' 'https://raw.githubusercontent.com/jrsoftware/issrc/is-6_7_4/Files/Languages/Unofficial/ChineseSimplified.isl' '7D544B9BB1D142CFA11F2E5D3CC8ABE2E55F8E066C5124E3772675AA236E1278'

$resources = @(
    'mouseTOOLmrpt.ico','models.ini','dpi-gain.ini','avatar.ini','avatar_a9.png','avatar_default.png',
    'avatar_m3pro.png','avatar_razer.png','avatar_v12l.png','avatar_v12m.png','avatar_x1.png',
    'ClickSync-LICENSE.txt','ClickSync-MIT.txt','README.md','ADAPTING.md'
)
foreach ($file in $resources) {
    Copy-Item -LiteralPath (Join-Path $PSScriptRoot $file) -Destination $release -Force
}
Copy-Item -LiteralPath "$build\mouseTOOLmrpt.exe","$build\AvatarSetup.exe","$cache\ClickSyncMouseTester.exe" -Destination $release -Force
$version = (Get-Item -LiteralPath "$release\mouseTOOLmrpt.exe").VersionInfo.ProductVersion
if (($version -match '-beta\.') -ne [bool]$Beta) { throw "Unexpected package version: $version" }
$options = @('/Qp')
if ($Beta) { $options += '/DBetaBuild' }
& $compiler @options (Join-Path $PSScriptRoot 'installer\mouseTOOLmrpt.iss')
if ($LASTEXITCODE -ne 0) { throw 'Inno Setup failed.' }
Get-FileHash -Algorithm SHA256 -LiteralPath "$PSScriptRoot\dist\mouseTOOLmrpt-Setup-$version.exe"
