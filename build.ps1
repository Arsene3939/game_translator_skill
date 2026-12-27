$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$srcDir = Join-Path $root 'src'
$binDir = Join-Path $root 'bin'
New-Item -ItemType Directory -Force $binDir | Out-Null

$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
$fw  = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
$wpf = Join-Path $fw 'WPF'
$winmd = 'C:\Windows\System32\WinMetadata'
$outExe = Join-Path $binDir 'GameTranslator.exe'

$sources = @(
  (Join-Path $srcDir 'Native.cs'),
  (Join-Path $srcDir 'WindowCaptureService.cs'),
  (Join-Path $srcDir 'Models.cs'),
  (Join-Path $srcDir 'DirectLlmClient.cs'),
  (Join-Path $srcDir 'OneOcrProvider.cs'),
  (Join-Path $srcDir 'RapidOcrProvider.cs'),
  (Join-Path $srcDir 'OcrEngineService.cs'),
  (Join-Path $srcDir 'Detectors.cs'),
  (Join-Path $srcDir 'Detectors.WutheringWaves.cs'),
  (Join-Path $srcDir 'Detectors.WutheringWavesMain.cs'),
  (Join-Path $srcDir 'Detectors.HonkaiStarRail.cs'),
  (Join-Path $srcDir 'Detectors.GenshinImpact.cs'),
  (Join-Path $srcDir 'Detectors.SilverPalace.cs'),
  (Join-Path $srcDir 'Detectors.StellaSora.cs'),
  (Join-Path $srcDir 'IpcStore.cs'),
  (Join-Path $srcDir 'NoteService.cs'),
  (Join-Path $srcDir 'AgentGateway.cs'),
  (Join-Path $srcDir 'WatcherService.cs'),
  (Join-Path $srcDir 'SnipOverlayWindow.cs'),
  (Join-Path $srcDir 'SubtitleOverlayWindow.cs'),
  (Join-Path $srcDir 'MainWindow.cs'),
  (Join-Path $srcDir 'Program.cs')
)

$refs = @(
  'System.dll',
  'System.Core.dll',
  'System.Drawing.dll',
  'System.Xaml.dll',
  'System.Runtime.dll',
  'System.Web.Extensions.dll',
  (Join-Path $fw 'System.Runtime.WindowsRuntime.dll'),
  (Join-Path $fw 'System.Runtime.InteropServices.WindowsRuntime.dll'),
  (Join-Path $wpf 'PresentationCore.dll'),
  (Join-Path $wpf 'PresentationFramework.dll'),
  (Join-Path $wpf 'WindowsBase.dll'),
  (Join-Path $winmd 'Windows.Foundation.winmd'),
  (Join-Path $winmd 'Windows.Globalization.winmd'),
  (Join-Path $winmd 'Windows.Graphics.winmd'),
  (Join-Path $winmd 'Windows.Media.winmd'),
  (Join-Path $winmd 'Windows.Storage.winmd')
)

$cscArgs = @(
  '/nologo',
  '/utf8output',
  '/codepage:65001',
  '/target:winexe',
  '/optimize+',
  '/platform:x64',
  "/out:$outExe"
) + ($refs | ForEach-Object { "/r:$_" }) + $sources

& $csc @cscArgs
if ($LASTEXITCODE -ne 0) { throw "Build failed with exit code $LASTEXITCODE" }
Write-Output "Built: $outExe"

# Also build the lightweight Stdio MCP bridge (skip cleanly if locked & unchanged)
$mcpSrc = Join-Path $srcDir 'GtMcpBridge.cs'
$mcpExe = Join-Path $binDir 'GtMcpBridge.exe'
if (Test-Path $mcpSrc) {
  $needMcp = (-not (Test-Path $mcpExe)) -or ((Get-Item $mcpSrc).LastWriteTimeUtc -gt (Get-Item $mcpExe).LastWriteTimeUtc)
  if ($needMcp) {
    $mcpArgs = @(
      '/nologo',
      '/utf8output',
      '/codepage:65001',
      '/target:exe',
      '/optimize+',
      '/platform:x64',
      "/out:$mcpExe",
      '/r:System.dll',
      '/r:System.Core.dll',
      '/r:System.Web.Extensions.dll',
      $mcpSrc
    )
    $mcpOut = & $csc @mcpArgs 2>&1
    if ($LASTEXITCODE -ne 0) {
      $mcpText = ($mcpOut | Out-String)
      if ((Test-Path $mcpExe) -and ($mcpText -match 'CS0016|CS2012|being used by another process|access is denied')) {
        Write-Warning "GtMcpBridge.exe rebuild skipped (held open by running agy MCP host); close agy and re-run build.ps1 if GtMcpBridge.cs changed."
      } else {
        Write-Output $mcpOut
        throw "GtMcpBridge.exe compilation failed with exit code $LASTEXITCODE"
      }
    } else {
      Write-Output "Built: $mcpExe"
    }
  }
}
