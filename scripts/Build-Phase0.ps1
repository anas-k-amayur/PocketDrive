[CmdletBinding()]
param(
    [string] $DotnetPath = 'dotnet',
    [string] $GradlePath,
    [switch] $WindowsOnly,
    [switch] $AndroidOnly,
    [switch] $Arm64
)

$ErrorActionPreference = 'Stop'
if ($WindowsOnly -and $AndroidOnly) {
    throw 'Choose WindowsOnly or AndroidOnly.'
}
if ($AndroidOnly -and $Arm64) {
    throw 'Arm64 applies to the Windows build.'
}

$workspace = Split-Path -Parent $PSScriptRoot
$output = Join-Path $workspace 'artifacts\gallery'
New-Item -ItemType Directory -Path $output -Force | Out-Null

function Assert-ExitCode([string] $Action) {
    if ($LASTEXITCODE -ne 0) {
        throw "$Action failed with exit code $LASTEXITCODE."
    }
}

function Copy-WindowsNotices([string] $ProjectPath, [string] $PublishDirectory) {
    $noticeDirectory = Join-Path $PublishDirectory 'licenses'
    New-Item -ItemType Directory -Path $noticeDirectory -Force | Out-Null
    Copy-Item -LiteralPath (Join-Path $workspace 'THIRD_PARTY_LICENSES.md') -Destination $noticeDirectory
    Copy-Item -Path (Join-Path $workspace 'licenses\*.txt') -Destination $noticeDirectory
    Copy-Item -LiteralPath (Join-Path $workspace 'docs\MAP_DATA_LICENSES.md') -Destination $noticeDirectory

    $assetsPath = Join-Path (Split-Path -Parent $ProjectPath) 'obj\project.assets.json'
    $assets = Get-Content -LiteralPath $assetsPath -Raw | ConvertFrom-Json
    foreach ($framework in $assets.project.frameworks.PSObject.Properties.Value) {
        foreach ($package in $framework.downloadDependencies) {
            if ($package.name -notlike 'Microsoft.*.App.Runtime.*') { continue }
            $version = $package.version.TrimStart('[').Split(',')[0]
            foreach ($packageFolder in $assets.packageFolders.PSObject.Properties.Name) {
                $cachePath = Join-Path $packageFolder "$($package.name.ToLowerInvariant())\$version"
                if (!(Test-Path -LiteralPath $cachePath -PathType Container)) { continue }
                foreach ($file in (Get-ChildItem -LiteralPath $cachePath -File | Where-Object Name -Match '^(license|third-party-notices)(\.txt)?$')) {
                    Copy-Item -LiteralPath $file.FullName -Destination (Join-Path $noticeDirectory "$($package.name).$($file.Name)")
                }
            }
        }
    }
    return $noticeDirectory
}

if (!$AndroidOnly) {
    $testProject = Join-Path $workspace 'windows\PocketDrive.Tests\PocketDrive.Tests.csproj'
    $desktopProject = Join-Path $workspace 'windows\PocketDrive.Desktop\PocketDrive.Desktop.csproj'
    $testBuildDirectory = Join-Path (Split-Path -Parent $testProject) 'obj\phase0-artifacts'
    & $DotnetPath run --project $testProject -c Release --artifacts-path $testBuildDirectory
    Assert-ExitCode 'Windows localhost integration tests'
    & $DotnetPath run --project (Join-Path $workspace 'windows\PocketDrive.Desktop.Tests') -c Release
    Assert-ExitCode 'WPF map rendering tests'

    $architectures = @('win-x64')
    if ($Arm64) { $architectures += 'win-arm64' }
    foreach ($architecture in $architectures) {
        $name = "PocketDrive.Desktop-$architecture"
        $publishDirectory = Join-Path $output $name
        $publishArgs = @('publish', $desktopProject, '-c', 'Release', '-r', $architecture,
            '--self-contained', 'true', '-p:PublishSingleFile=true',
            '-p:IncludeNativeLibrariesForSelfExtract=true', '-p:DebugType=None', '-o', $publishDirectory)
        & $DotnetPath @publishArgs
        Assert-ExitCode "Windows $architecture publication"
        $exe = Join-Path $publishDirectory 'PocketDrive.Desktop.exe'
        $zip = Join-Path $output "$name.zip"
        $notices = Copy-WindowsNotices $desktopProject $publishDirectory
        Compress-Archive -Path $exe, $notices -DestinationPath $zip -Force
    }
}

if (!$WindowsOnly) {
    $androidProject = Join-Path $workspace 'android'
    if (!$GradlePath) {
        $GradlePath = Join-Path $androidProject 'gradlew.bat'
        if (!(Test-Path -LiteralPath $GradlePath -PathType Leaf)) {
            $GradlePath = 'gradle'
        }
    }
    Push-Location $androidProject
    try {
        & $GradlePath ':app:testDebugUnitTest' ':app:assembleDebug' '--console=plain'
        Assert-ExitCode 'Android debug build and unit tests'
    }
    finally {
        Pop-Location
    }
    $apk = Join-Path $output 'PocketDrive-debug.apk'
    Copy-Item -LiteralPath (Join-Path $androidProject 'app\build\outputs\apk\debug\app-debug.apk') -Destination $apk
}

$artifactPaths = @(
    'PocketDrive-debug.apk'
    'PocketDrive.Desktop-win-x64/PocketDrive.Desktop.exe'
    'PocketDrive.Desktop-win-x64.zip'
    'PocketDrive.Desktop-win-arm64/PocketDrive.Desktop.exe'
    'PocketDrive.Desktop-win-arm64.zip'
)
$checksums = foreach ($relativePath in $artifactPaths) {
    $path = Join-Path $output $relativePath
    if (Test-Path -LiteralPath $path -PathType Leaf) {
        $digest = (Get-FileHash -LiteralPath $path -Algorithm SHA256).Hash.ToLowerInvariant()
        "$digest  $relativePath"
    }
}
$checksums | Set-Content -LiteralPath (Join-Path $output 'SHA256SUMS.txt') -Encoding ASCII
$checksums
