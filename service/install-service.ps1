[CmdletBinding()]
param(
    [string]$Configuration = "Release",
    [string]$ServiceName = "SpotlightIndexService",
    [switch]$SelfContained
)

$ErrorActionPreference = "Stop"

$currentPrincipal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Bu betik Yönetici (Administrator) olarak çalıştırılmalıdır."
    exit 1
}

$ServiceRoot = Split-Path -Parent $MyInvocation.MyCommand.Path
$ProjectPath = Join-Path $ServiceRoot "Spotlight.IndexService\Spotlight.IndexService.csproj"
$PublishDir  = Join-Path $ServiceRoot "publish\win-x64"
$ExePath     = Join-Path $PublishDir "Spotlight.IndexService.exe"

if (-not (Test-Path $ProjectPath)) {
    Write-Error "Proje dosyası bulunamadı: $ProjectPath"
    exit 1
}

# Mevcut hizmet varsa once durdur ve kaldir.
$existing = & sc.exe query $ServiceName 2>$null
if ($LASTEXITCODE -eq 0) {
    Write-Host "Mevcut '$ServiceName' hizmeti durduruluyor..."
    & sc.exe stop $ServiceName | Out-Null
    Start-Sleep -Seconds 2
    & sc.exe delete $ServiceName | Out-Null
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Mevcut hizmet silinemedi: $ServiceName"
        exit 1
    }
    Start-Sleep -Seconds 1
}

Write-Host "Spotlight.IndexService yayınlanıyor ($Configuration, win-x64)..."
$selfContainedArg = if ($SelfContained.IsPresent) { "true" } else { "false" }
& dotnet publish $ProjectPath -c $Configuration -r win-x64 --self-contained $selfContainedArg -o $PublishDir
if ($LASTEXITCODE -ne 0) {
    Write-Error "dotnet publish başarısız oldu."
    exit 1
}

if (-not (Test-Path $ExePath)) {
    Write-Error "Yayınlanan çalıştırılabilir dosya bulunamadı: $ExePath"
    exit 1
}

Write-Host "Windows Hizmeti oluşturuluyor: $ServiceName"
$binPath = "`"$ExePath`""
& sc.exe create $ServiceName binPath= $binPath start= auto DisplayName= "Spotlight Index Service"
if ($LASTEXITCODE -ne 0) {
    Write-Error "Hizmet oluşturulamadı."
    exit 1
}

& sc.exe description $ServiceName "Spotlight için arka plan NTFS MFT ve USN Journal dosya indeksleme hizmeti." | Out-Null
& sc.exe failure $ServiceName reset= 86400 actions= restart/5000/restart/15000/restart/30000 | Out-Null

Write-Host "Hizmet başlatılıyor..."
& sc.exe start $ServiceName
if ($LASTEXITCODE -ne 0) {
    Write-Error "Hizmet başlatılamadı."
    exit 1
}

Write-Host "Tamamlandı. '$ServiceName' kuruldu ve çalışıyor."
