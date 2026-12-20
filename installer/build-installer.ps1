param(
    [string]$CertThumbprint = '',
    [string]$TimestampUrl = 'http://timestamp.digicert.com'
)

$ErrorActionPreference = 'Stop'

$projectPath = 'D:\Project\Spotlight\Spotlight.csproj'
$serviceProjectPath = 'D:\Project\Spotlight\service\Spotlight.IndexService\Spotlight.IndexService.csproj'
$serviceScriptsDir = 'D:\Project\Spotlight\service'
$publishDir = 'D:\Project\Spotlight\artifacts\publish\win-x64'
$servicePublishDir = Join-Path $publishDir 'service'
$packInstallerProject = 'D:\Project\Spotlight\installer\PackInstaller\PackInstaller.csproj'
$setupOutputPath = 'D:\Project\Spotlight\artifacts\Spotlight-Setup-1.2.0.exe'

function Resolve-SignTool {
    $cmd = Get-Command signtool.exe -ErrorAction SilentlyContinue
    if ($cmd) {
        return $cmd.Source
    }

    $kitsRoot = Join-Path ${env:ProgramFiles(x86)} 'Windows Kits\10\bin'
    if (Test-Path $kitsRoot) {
        $candidate = Get-ChildItem -Path $kitsRoot -Filter 'signtool.exe' -Recurse -ErrorAction SilentlyContinue |
            Where-Object { $_.FullName -match '\\x64\\signtool\.exe$' } |
            Sort-Object FullName -Descending |
            Select-Object -First 1
        if ($candidate) {
            return $candidate.FullName
        }
    }

    return $null
}

function Invoke-CodeSign {
    param(
        [Parameter(Mandatory = $true)][string]$SignToolPath,
        [Parameter(Mandatory = $true)][string]$FilePath
    )

    Write-Host "Signing $FilePath..."
    & $SignToolPath sign /sha1 $CertThumbprint /fd SHA256 /tr $TimestampUrl /td SHA256 $FilePath
    if ($LASTEXITCODE -ne 0) {
        throw "signtool.exe failed for '$FilePath' with exit code $LASTEXITCODE."
    }
}

$shouldSign = -not [string]::IsNullOrWhiteSpace($CertThumbprint)
$signToolPath = $null
if ($shouldSign) {
    $signToolPath = Resolve-SignTool
    if (-not $signToolPath) {
        Write-Warning 'CertThumbprint was provided, but signtool.exe was not found in PATH or Windows Kits. Skipping Authenticode signing.'
        $shouldSign = $false
    }
}

Write-Host 'Publishing Spotlight (Release, win-x64, self-contained)...'
dotnet publish $projectPath `
    -c Release `
    -r win-x64 `
    --self-contained true `
    -p:PublishReadyToRun=true `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $publishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish failed with exit code $LASTEXITCODE."
}

Write-Host 'Publishing Spotlight.IndexService (Release, win-x64, framework-dependent)...'
dotnet publish $serviceProjectPath `
    -c Release `
    -r win-x64 `
    --self-contained false `
    -p:DebugType=none `
    -p:DebugSymbols=false `
    -o $servicePublishDir

if ($LASTEXITCODE -ne 0) {
    throw "dotnet publish for Spotlight.IndexService failed with exit code $LASTEXITCODE."
}

Copy-Item -Path (Join-Path $serviceScriptsDir 'install-service.ps1') -Destination $servicePublishDir -Force
Copy-Item -Path (Join-Path $serviceScriptsDir 'uninstall-service.ps1') -Destination $servicePublishDir -Force

if ($shouldSign) {
    Invoke-CodeSign -SignToolPath $signToolPath -FilePath (Join-Path $publishDir 'Spotlight.exe')
}

Write-Host 'Packing Spotlight installer with SetupBuilder.Core...'
dotnet run --project $packInstallerProject -c Release

if ($LASTEXITCODE -ne 0) {
    throw "PackInstaller failed with exit code $LASTEXITCODE."
}

if ($shouldSign) {
    Invoke-CodeSign -SignToolPath $signToolPath -FilePath $setupOutputPath
}

Write-Host 'Installer build completed.'
