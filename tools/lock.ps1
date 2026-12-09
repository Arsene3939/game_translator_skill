# Cross-agent mutex based on atomic directory creation.
#   lock.ps1 acquire <name> <owner> [-TimeoutSec 600] [-StaleSec 180]
#   lock.ps1 release <name> <owner>
#   lock.ps1 status  <name>
# Locks older than StaleSec are considered abandoned and broken.
param(
  [Parameter(Mandatory = $true, Position = 0)][ValidateSet('acquire', 'release', 'status')][string]$Action,
  [Parameter(Mandatory = $true, Position = 1)][string]$Name,
  [Parameter(Position = 2)][string]$Owner = 'unknown',
  [int]$TimeoutSec = 600,
  [int]$StaleSec = 180
)
$root = Join-Path $PSScriptRoot '..\state\locks'
New-Item -ItemType Directory -Force $root | Out-Null
$dir = Join-Path $root $Name
$ownerFile = Join-Path $dir 'owner.txt'

function Read-Owner { if (Test-Path $ownerFile) { (Get-Content $ownerFile -Raw).Trim() } else { '' } }

switch ($Action) {
  'acquire' {
    $deadline = (Get-Date).AddSeconds($TimeoutSec)
    while ($true) {
      try {
        New-Item -ItemType Directory -Path $dir -ErrorAction Stop | Out-Null
        Set-Content -Path $ownerFile -Value $Owner -Encoding UTF8
        Write-Output "ACQUIRED $Name by $Owner"
        exit 0
      } catch {
        if ((Read-Owner) -eq $Owner) { (Get-Item $dir).LastWriteTime = Get-Date; Write-Output "ACQUIRED $Name by $Owner (already held, refreshed)"; exit 0 }
        $age = ((Get-Date) - (Get-Item $dir -ErrorAction SilentlyContinue).LastWriteTime).TotalSeconds
        if ($age -gt $StaleSec) { Remove-Item -Recurse -Force $dir -ErrorAction SilentlyContinue; continue }
        if ((Get-Date) -gt $deadline) { Write-Output "TIMEOUT $Name held by $(Read-Owner)"; exit 1 }
        Start-Sleep -Milliseconds 700
      }
    }
  }
  'release' {
    if ((Test-Path $dir) -and ((Read-Owner) -eq $Owner)) { Remove-Item -Recurse -Force $dir; Write-Output "RELEASED $Name" }
    else { Write-Output "NOT_HELD $Name (owner: $(Read-Owner))" }
  }
  'status' {
    if (Test-Path $dir) { Write-Output "HELD $Name by $(Read-Owner)" } else { Write-Output "FREE $Name" }
  }
}
