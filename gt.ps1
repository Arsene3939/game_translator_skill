<#
.SYNOPSIS
  PowerShell front-end (`gt.ps1`) for Antigravity translator subagents.
  Mirrors the bash `gt` shim using the exact same AgentGateway HTTP protocol + gt_agent.ps1 fallback.

.USAGE
  Set-ExecutionPolicy -Scope Process Bypass; & <skill_dir>\gt.ps1 start
  Set-ExecutionPolicy -Scope Process Bypass; & <skill_dir>\gt.ps1
  Set-ExecutionPolicy -Scope Process Bypass; & <skill_dir>\gt.ps1 @'
  說話者|譯文
  '@
  Set-ExecutionPolicy -Scope Process Bypass; & <skill_dir>\gt.ps1 '說話者|譯文'
#>
[CmdletBinding()]
param(
  [Parameter(Position = 0, ValueFromRemainingArguments = $true)]
  [string[]]$RawArgs
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$utf8NoBom = New-Object Text.UTF8Encoding($false)

# --- Diagnostics: which path served this call (gateway vs fallback) -> state\ipc\gt_path.log (last 200 lines).
# Never prints to stdout. ps_ms = PowerShell process start -> script start (run_command spawn overhead).
$script:gtSw = [Diagnostics.Stopwatch]::StartNew()
$script:gtPsMs = -1
try { $script:gtPsMs = [int]((Get-Date) - [Diagnostics.Process]::GetCurrentProcess().StartTime).TotalMilliseconds } catch {}
$script:gwReason = ''
$script:gwConnectMs = -1
$script:gwRespMs = -1
function Write-GtPathLog([string]$path, [string]$reason) {
  try {
    $logFile = Join-Path $dir 'state\ipc\gt_path.log'
    $line = '{0} pid={1} mode={2} reply={3} wait={4} path={5} ps_ms={6} connect_ms={7} gw_ms={8} total_ms={9} reason={10}' -f `
      (Get-Date).ToString('yyyy-MM-dd HH:mm:ss.fff'), $PID, $mode, $(if ($reply) { 1 } else { 0 }), $wait, $path,
      $script:gtPsMs, $script:gwConnectMs, $script:gwRespMs, $script:gtSw.ElapsedMilliseconds, ($reason -replace '[\r\n]+', ' ')
    $lines = New-Object Collections.Generic.List[string]
    if ([IO.File]::Exists($logFile)) { $lines.AddRange([IO.File]::ReadAllLines($logFile, $utf8NoBom)) }
    $lines.Add($line)
    if ($lines.Count -gt 200) { $lines.RemoveRange(0, $lines.Count - 200) }
    [IO.File]::WriteAllLines($logFile, $lines.ToArray(), $utf8NoBom)
  } catch {}
}

$dir = if ($env:GT_DIR) { [IO.Path]::GetFullPath($env:GT_DIR) } else { $PSScriptRoot }
$wait = 100
if ($env:GT_WAIT) { [void][int]::TryParse($env:GT_WAIT, [ref]$wait) }

$mode = 'next'
$parts = New-Object Collections.Generic.List[string]
if ($RawArgs) {
  foreach ($a in $RawArgs) { $parts.Add($a) }
}
if ($parts.Count -gt 0 -and $parts[0] -eq 'start') {
  $mode = 'start'
  $parts.RemoveAt(0)
}
if ($parts.Count -gt 0 -and $parts[0] -eq 'wait') {
  $parts.RemoveAt(0)
}
$reply = ($parts -join ' ').Trim()

# Also accept piped stdin if no reply arg was supplied
if (-not $reply -and $MyInvocation.ExpectingInput) {
  $piped = @($input) -join "`n"
  if ($piped) { $reply = $piped.Trim() }
}

function Invoke-Gateway([int]$port, [string]$reqMode, [int]$reqWait, [string]$bodyText) {
  $client = New-Object Net.Sockets.TcpClient
  try {
    $client.NoDelay = $true
    $cSw = [Diagnostics.Stopwatch]::StartNew()
    $ar = $client.BeginConnect('127.0.0.1', $port, $null, $null)
    if (-not $ar.AsyncWaitHandle.WaitOne(350, $false)) { $script:gwReason = "connect_timeout_350ms port=$port"; return $null }
    $client.EndConnect($ar)
    $script:gwConnectMs = [int]$cSw.ElapsedMilliseconds
    $client.SendTimeout = 5000
    $client.ReceiveTimeout = ($reqWait + 20) * 1000

    $bodyBytes = $utf8NoBom.GetBytes($bodyText)
    $reqHead = "POST /gt?mode=$reqMode&wait=$reqWait&style=ps HTTP/1.1`r`n" +
               "Host: 127.0.0.1:$port`r`n" +
               "Content-Type: text/plain; charset=utf-8`r`n" +
               "Content-Length: $($bodyBytes.Length)`r`n" +
               "Connection: close`r`n`r`n"
    $headBytes = [Text.Encoding]::ASCII.GetBytes($reqHead)

    $stream = $client.GetStream()
    $stream.Write($headBytes, 0, $headBytes.Length)
    if ($bodyBytes.Length -gt 0) { $stream.Write($bodyBytes, 0, $bodyBytes.Length) }
    $stream.Flush()

    $ms = New-Object IO.MemoryStream
    $buf = New-Object byte[] 8192
    while ($true) {
      $n = $stream.Read($buf, 0, $buf.Length)
      if ($n -le 0) { break }
      $ms.Write($buf, 0, $n)
    }
    $rawBytes = $ms.ToArray()
    $ms.Dispose()
    $script:gwRespMs = [int]$cSw.ElapsedMilliseconds
    if ($rawBytes.Length -eq 0) { $script:gwReason = 'empty_response'; return $null }

    # Split HTTP headers from UTF-8 body at \r\n\r\n
    $splitIdx = -1
    for ($i = 0; $i -le $rawBytes.Length - 4; $i++) {
      if ($rawBytes[$i] -eq 13 -and $rawBytes[$i + 1] -eq 10 -and $rawBytes[$i + 2] -eq 13 -and $rawBytes[$i + 3] -eq 10) {
        $splitIdx = $i
        break
      }
    }
    if ($splitIdx -lt 0) { $script:gwReason = "no_header_end bytes=$($rawBytes.Length)"; return $null }

    $statusHeader = [Text.Encoding]::ASCII.GetString($rawBytes, 0, $splitIdx)
    if ($statusHeader -notmatch '^HTTP/1\.[01]\s+200\b') { $script:gwReason = 'http_non200: ' + ($statusHeader -split "`r`n")[0]; return $null }

    $bodyOffset = $splitIdx + 4
    $bodyLen = $rawBytes.Length - $bodyOffset
    if ($bodyLen -le 0) { $script:gwReason = 'empty_body'; return $null }
    return $utf8NoBom.GetString($rawBytes, $bodyOffset, $bodyLen).TrimEnd("`r", "`n")
  }
  catch {
    $script:gwReason = 'exception: ' + $_.Exception.GetType().Name + ': ' + $_.Exception.Message
    return $null
  }
  finally {
    try { $client.Close() } catch {}
  }
}

$portFile = Join-Path $dir 'state\ipc\gateway_port.txt'
if ($env:GT_NO_GATEWAY) {
  $script:gwReason = 'GT_NO_GATEWAY set'
} elseif (-not [IO.File]::Exists($portFile)) {
  $script:gwReason = "no_port_file ($portFile)"
} else {
  $portStr = ''
  try { $portStr = [IO.File]::ReadAllText($portFile, $utf8NoBom).Trim() } catch { $script:gwReason = 'port_file_read_error: ' + $_.Exception.Message }
  $portNum = 0
  if ([int]::TryParse($portStr, [ref]$portNum) -and $portNum -gt 0) {
    $out = Invoke-Gateway $portNum $mode $wait $reply
    if ($out) {
      Write-GtPathLog 'gateway' ''
      Write-Output $out
      return
    }
    if (-not $script:gwReason) { $script:gwReason = 'gateway_returned_null' }
  } elseif (-not $script:gwReason) {
    $script:gwReason = "bad_port_value '$portStr'"
  }
}

# Fallback: invoke gt_agent.ps1 IN-PROCESS (0 ms spawn overhead, works 100% inside Antigravity sandbox)
$ipcDir = Join-Path $dir 'state\ipc'
[void][IO.Directory]::CreateDirectory($ipcDir)
$fallbackScript = Join-Path $PSScriptRoot 'gt_agent.ps1'
try {
  if ($reply) {
    $replyFile = Join-Path $ipcDir 'agent_reply.txt'
    [IO.File]::WriteAllText($replyFile, $reply, $utf8NoBom)
    & $fallbackScript -Mode $mode -WaitSec $wait -Style ps -ReplyFile $replyFile
  } else {
    & $fallbackScript -Mode $mode -WaitSec $wait -Style ps
  }
} finally {
  Write-GtPathLog 'fallback' $script:gwReason
}
