param(
    [string]$Drive = "P:", [int]$AdbPort = 5038, [string]$Serial = "",
    [string[]]$Suites = @("safety", "integrity", "stress", "speed"),
    [int]$BigMB = 2048
)
# Runs the suites against a mounted Phonestick drive (default: your own P:, over Wi-Fi).
# Before a release: tests\run.ps1 on the real phone, and tests\run-emulators.ps1.
$work = Join-Path $env:TEMP "phonestick-tests"; New-Item -ItemType Directory -Force $work | Out-Null
Remove-Item (Join-Path $work "results.jsonl") -ErrorAction SilentlyContinue
if (-not (Test-Path "$Drive\")) { throw "$Drive is not mounted: open the phone in Phonestick first" }
foreach ($s in $Suites) {
    "== $s"
    $a = @{ Drive = $Drive; AdbPort = $AdbPort; Serial = $Serial }
    if ($s -eq "stress") { $a.BigMB = $BigMB }
    & "$PSScriptRoot\$s.ps1" @a
}
$r = Get-Content (Join-Path $work "results.jsonl") | ConvertFrom-Json
$failed = ($r | Where-Object { $_.Failed } | Measure-Object -Property Failed -Sum).Sum
"== total: $(($r | Measure-Object -Property Passed -Sum).Sum) passed, $([int]$failed) failed"
if ($failed) { exit 1 }
