param(
  [switch]$Json
)

$process = Get-CimInstance Win32_Process -Filter "Name='LeagueClientUx.exe'" | Select-Object -First 1
if ($null -eq $process) {
  Write-Error "LeagueClientUx.exe was not found"
  exit 1
}

if ($Json) {
  [pscustomobject]@{
    processId = $process.ProcessId
    commandLine = $process.CommandLine
  } | ConvertTo-Json -Compress
} else {
  $process.CommandLine
}
