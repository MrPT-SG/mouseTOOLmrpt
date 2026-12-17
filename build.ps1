param([switch]$Test)
$ErrorActionPreference = 'Stop'
$compiler = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (!(Test-Path -LiteralPath $compiler)) { throw 'The .NET Framework C# compiler was not found.' }
Push-Location -LiteralPath $PSScriptRoot
try {
    $output = Join-Path $PSScriptRoot 'build'
    New-Item -ItemType Directory -Path $output -Force | Out-Null
    $runtimeResources = @(
        'models.ini','avatar.ini','avatar_a9.png','avatar_default.png','avatar_m3pro.png',
        'avatar_razer.png','avatar_v12l.png','avatar_v12m.png','avatar_x1.png'
    )
    foreach ($file in $runtimeResources) {
        $source = Join-Path $PSScriptRoot $file
        if (!(Test-Path -LiteralPath $source -PathType Leaf)) { throw "Missing runtime resource: $source" }
        Copy-Item -LiteralPath $source -Destination $output -Force
    }
    foreach ($line in Get-Content -LiteralPath (Join-Path $output 'avatar.ini')) {
        if ($line -match '^\s*([^#;=]+?)\s*=\s*(.+?)\s*$' -and $Matches[1].Trim() -ine 'size' -and $Matches[2][0] -ne '#') {
            $avatarValue = $Matches[2]
            $avatarFile = if ([IO.Path]::IsPathRooted($avatarValue)) { $avatarValue } else { Join-Path $output $avatarValue }
            if (!(Test-Path -LiteralPath $avatarFile -PathType Leaf)) { throw "Avatar resource referenced by avatar.ini is missing: $avatarFile" }
        }
    }
    $sources = @('mouseTOOLmrpt.cs','ActiveMouse.cs','RefreshProfiles.cs','BatteryComparison.cs','PortableConfig.cs','DeviceSettingsForm.cs','ReleaseCheck.cs')
    $common = @('/nologo','/platform:anycpu','/langversion:5','/optimize+','/codepage:65001','/r:System.dll','/r:System.Core.dll','/r:System.Drawing.dll','/r:System.Windows.Forms.dll','/r:System.IO.Compression.dll','/r:System.Net.Http.dll','/r:System.Runtime.Serialization.dll')
    & $compiler @common /target:winexe /main:mouseTOOLmrpt.Program /win32icon:mouseTOOLmrpt.ico /out:build\mouseTOOLmrpt.exe @sources
    if ($LASTEXITCODE -ne 0) { throw 'mouseTOOLmrpt compilation failed.' }
    & $compiler @common /target:winexe /out:build\AvatarSetup.exe AvatarSetup.cs
    if ($LASTEXITCODE -ne 0) { throw 'AvatarSetup compilation failed.' }
    if ($Test) {
        $testDir = Join-Path $output 'tests'
        New-Item -ItemType Directory -Path $testDir -Force | Out-Null
        foreach ($case in Get-ChildItem -LiteralPath .\tests -Filter '*Tests.cs' -File | Sort-Object Name) {
            $entry = $case.BaseName
            $binary = Join-Path $testDir ($entry+'.exe')
            & $compiler @common /target:exe "/main:mouseTOOLmrpt.$entry" "/out:$binary" @sources $case.FullName
            if ($LASTEXITCODE -ne 0) { throw "$entry compilation failed." }
            & $binary
            if ($LASTEXITCODE -ne 0) { throw "$entry failed." }
        }
    }
    Write-Output "Build complete: $output"
}
finally { Pop-Location }
