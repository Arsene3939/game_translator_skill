<#
.SYNOPSIS
  PowerShell front-end (`gt_note.ps1`) for notebook inline-completion (`gt-noter`) subagent
  when MCP `gt_note_next` is not yet loaded in the active session.

.USAGE
  powershell -NoProfile -ExecutionPolicy Bypass -File D:\Agent\game_translator_skill\gt_note.ps1 -Mode start
  powershell -NoProfile -ExecutionPolicy Bypass -File D:\Agent\game_translator_skill\gt_note.ps1
  powershell -NoProfile -ExecutionPolicy Bypass -File D:\Agent\game_translator_skill\gt_note.ps1 -Id 12 -Completion '補全文字'
#>
[CmdletBinding()]
param(
  [ValidateSet('start', 'next')]
  [string]$Mode = 'next',
  [int]$Id = 0,
  [string]$Completion = '',
  [int]$Wait = 300
)

$ErrorActionPreference = 'Stop'
[Console]::OutputEncoding = [Text.Encoding]::UTF8
$utf8NoBom = New-Object Text.UTF8Encoding($false)

$dir = if ($env:GT_DIR) { [IO.Path]::GetFullPath($env:GT_DIR) } else { $PSScriptRoot }
if ($env:GT_NOTE_WAIT) { [void][int]::TryParse($env:GT_NOTE_WAIT, [ref]$Wait) }

$portFile = Join-Path $dir 'state\ipc\gateway_port.txt'
if (-not [IO.File]::Exists($portFile)) {
  Write-Output '筆記補全已停止（GameTranslator.exe 未連線）。請立刻結束，最後只回覆：STOPPED'
  exit 0
}

$portStr = ''
try { $portStr = [IO.File]::ReadAllText($portFile, $utf8NoBom).Trim() } catch {}
$portNum = 0
if (-not ([int]::TryParse($portStr, [ref]$portNum) -and $portNum -gt 0)) {
  Write-Output '筆記補全已停止（GameTranslator.exe 未連線）。請立刻結束，最後只回覆：STOPPED'
  exit 0
}

$client = New-Object Net.Sockets.TcpClient
try {
  $client.NoDelay = $true
  $ar = $client.BeginConnect('127.0.0.1', $portNum, $null, $null)
  if (-not $ar.AsyncWaitHandle.WaitOne(500, $false)) {
    Write-Output '筆記補全已停止（GameTranslator.exe 未連線）。請立刻結束，最後只回覆：STOPPED'
    exit 0
  }
  $client.EndConnect($ar)
  $client.SendTimeout = 5000
  $client.ReceiveTimeout = ($Wait + 20) * 1000

  $bodyBytes = $utf8NoBom.GetBytes($Completion)
  $reqHead = "POST /gt_note?mode=$Mode&id=$Id&wait=$Wait&style=ps HTTP/1.1`r`n" +
             "Host: 127.0.0.1:$portNum`r`n" +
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

  $splitIdx = -1
  for ($i = 0; $i -le $rawBytes.Length - 4; $i++) {
    if ($rawBytes[$i] -eq 13 -and $rawBytes[$i + 1] -eq 10 -and $rawBytes[$i + 2] -eq 13 -and $rawBytes[$i + 3] -eq 10) {
      $splitIdx = $i
      break
    }
  }
  if ($splitIdx -lt 0) {
    Write-Output '筆記補全已停止（GameTranslator.exe 未連線）。請立刻結束，最後只回覆：STOPPED'
    exit 0
  }
  $bodyOffset = $splitIdx + 4
  $bodyLen = $rawBytes.Length - $bodyOffset
  if ($bodyLen -le 0) {
    Write-Output '筆記補全已停止（GameTranslator.exe 未連線）。請立刻結束，最後只回覆：STOPPED'
    exit 0
  }
  $out = $utf8NoBom.GetString($rawBytes, $bodyOffset, $bodyLen).TrimEnd("`r", "`n")
  Write-Output $out
}
catch {
  Write-Output '筆記補全已停止（GameTranslator.exe 未連線）。請立刻結束，最後只回覆：STOPPED'
}
finally {
  try { $client.Close() } catch {}
}
