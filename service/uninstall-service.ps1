[CmdletBinding()]
param(
    [string]$ServiceName = "SpotlightIndexService"
)

$ErrorActionPreference = "Stop"

$currentPrincipal = [Security.Principal.WindowsPrincipal][Security.Principal.WindowsIdentity]::GetCurrent()
if (-not $currentPrincipal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    Write-Error "Bu betik Yönetici (Administrator) olarak çalıştırılmalıdır."
    exit 1
}

$existing = & sc.exe query $ServiceName 2>$null
if ($LASTEXITCODE -ne 0) {
    Write-Host "Hizmet bulunamadı: $ServiceName"
    exit 0
}

Write-Host "'$ServiceName' hizmeti durduruluyor..."
& sc.exe stop $ServiceName | Out-Null

for ($i = 0; $i -lt 15; $i++) {
    $stateOut = & sc.exe query $ServiceName 2>$null | Out-String
    if ($stateOut -match "STOPPED") {
        break
    }
    Start-Sleep -Seconds 1
}

Write-Host "'$ServiceName' hizmeti kaldırılıyor..."
& sc.exe delete $ServiceName
if ($LASTEXITCODE -ne 0) {
    Write-Error "Hizmet silinemedi: $ServiceName"
    exit 1
}

Write-Host "Tamamlandı. '$ServiceName' kaldırıldı."
