# Shared by the test scripts. Dot-source it after setting $Drive, $AdbPort and $Serial.
# The phone side is reached through Phonestick's own adb server (port 5038, or 5039 for the
# test copy that run-emulators.ps1 starts), so no other adb server is disturbed.
$ErrorActionPreference = "Continue"
$Root = "/storage/emulated/0"
$Work = Join-Path $env:TEMP "phonestick-tests"
New-Item -ItemType Directory -Force $Work | Out-Null

$script:AdbExe = @(
    "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe",
    (Get-Command adb.exe -ErrorAction SilentlyContinue).Source
) | Where-Object { $_ -and (Test-Path $_) } | Select-Object -First 1
if (-not $AdbExe) { throw "adb.exe not found (Android SDK platform-tools, or adb on PATH)" }

$script:ok = 0; $script:bad = 0; $script:failed = @()

function Invoke-Adb {
    $env:ANDROID_ADB_SERVER_PORT = "$AdbPort"
    $env:ADB_MDNS_AUTO_CONNECT = "0"
    & $AdbExe @args 2>&1
}

# The device to talk to: $Serial, or the only device Phonestick's adb server has.
function Get-Dev {
    if ($Serial) { return $Serial }
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($sw.ElapsedMilliseconds -lt 60000) {
        $l = Invoke-Adb devices | Select-String "`tdevice$" | Select-Object -First 1
        if ($l) { return ($l.Line -split "`t")[0] }
        Start-Sleep -Milliseconds 500
    }
    throw "no device on adb port $AdbPort"
}

function Sh($c) { (Invoke-Adb -s (Get-Dev) shell $c) -join "`n" }

function Get-PhoneMd5($rel) {
    $o = Sh "md5sum '$Root/$rel' 2>/dev/null"
    if ($o -match '^([0-9a-f]{32})') { $Matches[1] } else { "(missing)" }
}
# The phone's MD5 of a file once it equals $want, else what it is after $ms. Windows returns
# from a copy before the close reaches the phone; the close then puts the file in place.
function Wait-PhoneMd5($rel, $want, [int]$ms = 15000) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ($true) {
        $got = Get-PhoneMd5 $rel
        if ($got -eq $want -or $sw.ElapsedMilliseconds -ge $ms) {
            if ($sw.ElapsedMilliseconds -gt 1000) { "     ($($rel): $got after $($sw.ElapsedMilliseconds) ms)" | Out-Host }
            return $got
        }
        Start-Sleep -Milliseconds 300
    }
}
# Removes the test folder on the phone side, then waits until the drive shows it gone (the
# phone reports changes within a second or so; a user would not be faster than that).
function Clear-TestFolder {
    Sh "rm -rf '$Root/Download/phonestick-test'" | Out-Null
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ((Test-Path "$Drive\Download\phonestick-test") -and $sw.ElapsedMilliseconds -lt 8000) { Start-Sleep -Milliseconds 200 }
}
function Get-Md5Bytes($b) { ([BitConverter]::ToString([Security.Cryptography.MD5]::Create().ComputeHash($b)) -replace '-','').ToLower() }
function Get-Md5File($p) { (Get-FileHash -Algorithm MD5 -LiteralPath $p).Hash.ToLower() }
function Get-TempCount($dir) { (Sh "ls -a '$Root/$dir' | grep -c '^.phonestick-'").Trim() }
function New-RandomBytes([int]$mb, [int]$seed) { $b = New-Object byte[] ($mb * 1MB); (New-Object Random $seed).NextBytes($b); ,$b }

# A random file of $mb MB on the PC, written in 16 MB pieces (no huge arrays); returns its MD5.
function New-RandomFile($path, [int]$mb, [int]$seed) {
    $r = New-Object Random $seed; $buf = New-Object byte[] (16MB)
    $md5 = [Security.Cryptography.MD5]::Create(); $f = [IO.File]::Create($path)
    for ($left = $mb; $left -gt 0; $left -= 16) {
        $n = [Math]::Min(16, $left) * 1MB; $r.NextBytes($buf)
        $f.Write($buf, 0, $n); $null = $md5.TransformBlock($buf, 0, $n, $null, 0)
    }
    $f.Close(); $null = $md5.TransformFinalBlock((New-Object byte[] 0), 0, 0)
    ([BitConverter]::ToString($md5.Hash) -replace '-','').ToLower()
}

function Wait-Drive([int]$ms = 90000) {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (-not (Test-Path "$Drive\") -and $sw.ElapsedMilliseconds -lt $ms) { Start-Sleep -Milliseconds 300 }
    Start-Sleep 2
    Test-Path "$Drive\"
}
# After the phone side was cut: wait for the drive to go, then for Phonestick to bring it back.
function Wait-Reconnect {
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while ((Test-Path "$Drive\") -and $sw.ElapsedMilliseconds -lt 20000) { Start-Sleep -Milliseconds 300 }
    $null = Wait-Drive
}
function Stop-PhoneServer([switch]$Hard) {
    $sig = if ($Hard) { "-9 " } else { "" }
    Sh "pkill $sig-f 'psftp $Root' ; true" | Out-Null
}

function Check($name, $cond) {
    if ($cond) { $script:ok++; "  ok    $name" } else { $script:bad++; $script:failed += $name; "  FAIL  $name" }
}
function Show-Result($suite) {
    "${suite}: $ok passed, $bad failed"
    [pscustomobject]@{ Suite = $suite; Passed = $ok; Failed = $bad; Failures = ($failed -join "; ") } | ConvertTo-Json -Compress |
        Out-File -Append -Encoding utf8 (Join-Path $Work "results.jsonl")
}
function Measure-Ms($sb) { $sw = [Diagnostics.Stopwatch]::StartNew(); $null = & $sb; $sw.ElapsedMilliseconds }
