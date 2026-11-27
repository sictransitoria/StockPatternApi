# StockPatternAPIBot weekday scan (Task Scheduler entrypoint)
$ErrorActionPreference = "Continue"
$repo = (Resolve-Path (Join-Path $PSScriptRoot '..')).Path
$outDir = Join-Path $repo "scanHistoryLogs"
New-Item -ItemType Directory -Force -Path $outDir | Out-Null
$stamp = Get-Date -Format "yyyyMMdd_HHmmss"
$log = Join-Path $outDir "ScheduledScan_$stamp.log"

function Write-Log([string]$msg) {
  $line = "{0}  {1}" -f (Get-Date -Format "yyyy-MM-dd HH:mm:ss"), $msg
  Add-Content -Path $log -Value $line
  Write-Output $line
}

Write-Log "Starting StockPatternAPIBot weekday scan"
Set-Location $repo
$dotnet = (Get-Command dotnet -ErrorAction Stop).Source
$args = @("run","--project","StockPatternApi","--configuration","Release","--no-launch-profile","--","--stockpatternapibot-scan")
Write-Log ("Command: {0} {1}" -f $dotnet, ($args -join " "))

& $dotnet @args *>&1 | ForEach-Object {
  $text = "$_"
  Add-Content -Path $log -Value $text
  Write-Output $text
}
$code = $LASTEXITCODE
Write-Log ("Finished with exit code {0}. Log: {1}" -f $code, $log)
exit $code
