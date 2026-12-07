param(
    # AVD names, or "api<N>" to create one from system-images;android-N;google_apis;x86_64.
    [string[]]$Avds = @("api30", "api33", "api34", "api36"),
    # Where the system images live (sdkmanager --sdk_root=...), and where AVDs are kept.
    [string]$SdkRoot = "$env:LOCALAPPDATA\Android\Sdk",
    [string]$AvdHome = "$env:USERPROFILE\.android\avd",
    # The Phonestick build to test (dotnet build -c Release -o <dir>).
    [string]$App = "$PSScriptRoot\..\windows\bin\Release\net48",
    [string]$Drive = "O:",
    [string[]]$Suites = @("safety", "integrity", "stress", "speed"),
    [int]$BigMB = 512,
    # Delay added to everything sent to the phone, like a phone whose Wi-Fi dozes (about 250 ms
    # with the screen off). With it, speed.ps1's times show how many round trips each step needs.
    [int]$DelayMs = 0,
    # Log every request sshfs makes and every answer (Phonestick.config\phonestick.log of the test copy).
    [switch]$Trace,
    # Log only questions about paths and the phone's answers to them (barely changes timings).
    [switch]$TracePaths
)
# Runs the whole suite on Android emulators, one at a time, with a test copy of Phonestick
# beside your own: PHONESTICK_INSTANCE=test gives it its own tray mutex, adb server (port
# 5039), mount name and drive letter, and no Explorer windows, message boxes or update checks.
# Your own Phonestick and P: are left alone. Also runs the phone server's Go unit tests on
# each emulator when Go is installed.
$ErrorActionPreference = "Stop"
$port = 5039; $emuPort = 5560; $serial = "emulator-$emuPort"
$adb = "$env:LOCALAPPDATA\Android\Sdk\platform-tools\adb.exe"
$emulator = @("$SdkRoot\emulator\emulator.exe", "$env:LOCALAPPDATA\Android\Sdk\emulator\emulator.exe") | Where-Object { Test-Path $_ } | Select-Object -First 1
$env:ANDROID_ADB_SERVER_PORT = "$port"; $env:ADB_MDNS_AUTO_CONNECT = "0"
$env:ANDROID_SDK_ROOT = $SdkRoot; $env:ANDROID_AVD_HOME = $AvdHome
# The emulator only accepts an SDK folder that has platform-tools: link the main one in.
if (-not (Test-Path "$SdkRoot\platform-tools")) { cmd /c mklink /J "$SdkRoot\platform-tools" "$env:LOCALAPPDATA\Android\Sdk\platform-tools" | Out-Null }
$tmp = "D:\Temp\android-emulator"; if (-not (Test-Path D:\)) { $tmp = "$env:TEMP\android-emulator" }
New-Item -ItemType Directory -Force $tmp, $AvdHome | Out-Null
$env:ANDROID_TMP = $tmp
$work = Join-Path $env:TEMP "phonestick-tests"; New-Item -ItemType Directory -Force $work | Out-Null
$summary = @()

function Adb { $ErrorActionPreference = "Continue"; $o = & $adb @args 2>&1 | ForEach-Object { "$_" }; $o -join "`n" }

# Go unit tests of the phone server, built once for x86_64 emulators.
$goTests = $null
if (Get-Command go -ErrorAction SilentlyContinue) {
    $goTests = Join-Path $work "psftp-tests"
    Push-Location "$PSScriptRoot\..\phone-server"
    $env:GOOS = "linux"; $env:GOARCH = "amd64"; $env:CGO_ENABLED = "0"
    $ErrorActionPreference = "Continue"; go test -c -o $goTests . 2>&1 | Out-Null; $built = $LASTEXITCODE -eq 0; $ErrorActionPreference = "Stop"
    Remove-Item Env:GOOS, Env:GOARCH, Env:CGO_ENABLED
    Pop-Location
    if (-not $built) { $goTests = $null; "Go unit tests did not build" }
}

foreach ($avd in $Avds) {
    $name = $avd
    if ($avd -match '^api(\d+)$') {
        $name = "phonestick_api$($Matches[1])"
        $api = $Matches[1]
        if (-not (Test-Path "$AvdHome\$name.ini")) {
            # Written directly (avdmanager only knows the default SDK folder); the emulator fills in the rest.
            "creating AVD $name"
            New-Item -ItemType Directory -Force "$AvdHome\$name.avd" | Out-Null
            @("avd.ini.encoding=UTF-8", "path=$AvdHome\$name.avd", "target=android-$api") | Set-Content -Encoding ascii "$AvdHome\$name.ini"
            @("avd.ini.encoding=UTF-8", "abi.type=x86_64", "hw.cpu.arch=x86_64", "hw.cpu.ncore=4", "hw.ramSize=2048",
              "disk.dataPartition.size=6G", "hw.lcd.width=1080", "hw.lcd.height=2400", "hw.lcd.density=420",
              "image.sysdir.1=system-images\android-$api\google_apis\x86_64\", "tag.id=google_apis", "target=android-$api") |
                Set-Content -Encoding ascii "$AvdHome\$name.avd\config.ini"
        }
    }
    "==================== $name"
    $res = [ordered]@{ Avd = $name; Android = ""; Unit = "-"; Passed = 0; Failed = 0; Failures = ""; Times = $null }
    # The emulator keeps big temporary files: on $tmp (D: when there is one), not in %TEMP%.
    $keep = $env:TEMP, $env:TMP; $env:TEMP = $tmp; $env:TMP = $tmp
    $emu = Start-Process $emulator -ArgumentList "-avd $name -no-window -no-audio -no-boot-anim -no-snapshot-save -port $emuPort -gpu swiftshader_indirect" -PassThru -WindowStyle Hidden
    $env:TEMP, $env:TMP = $keep
    $tray = $null
    try {
        Adb start-server | Out-Null
        $sw = [Diagnostics.Stopwatch]::StartNew()
        while ((Adb -s $serial shell getprop sys.boot_completed).Trim() -ne "1") {
            if ($sw.Elapsed.TotalMinutes -gt 6) { throw "$name did not boot" }
            Start-Sleep 3
        }
        $res.Android = (Adb -s $serial shell getprop ro.build.version.release).Trim()
        "booted: Android $($res.Android) in $([int]$sw.Elapsed.TotalSeconds) s"

        if ($goTests) {
            Adb -s $serial push $goTests /data/local/tmp/psftp-tests | Out-Null
            $u = Adb -s $serial shell "chmod 755 /data/local/tmp/psftp-tests && cd /data/local/tmp && TMPDIR=/data/local/tmp ./psftp-tests; echo exit=`$?"
            $res.Unit = if ($u -match "exit=0") { "pass" } else { "FAIL" }
            Adb -s $serial shell rm -f /data/local/tmp/psftp-tests | Out-Null
            "Go unit tests: $($res.Unit)"
        }

        # A test copy of Phonestick that knows this emulator as its phone.
        $copy = Join-Path $tmp "phonestick-$name"; Remove-Item -Recurse -Force $copy -ErrorAction SilentlyContinue
        New-Item -ItemType Directory -Force "$copy\Phonestick.config" | Out-Null
        Copy-Item "$App\Phonestick.exe" $copy
        $sn = (Adb -s $serial shell getprop ro.serialno).Trim()
        @("PhoneSerial=$sn", "PhoneModel=$name", "Drive=$Drive", "IdleMinutes=0", "FirstRunDone=1", "CheckUpdates=0") |
            Set-Content -Encoding ascii "$copy\Phonestick.config\settings.ini"
        if ($Trace) { New-Item -ItemType File "$copy\Phonestick.config\trace-all" | Out-Null }
        if ($TracePaths) { New-Item -ItemType File "$copy\Phonestick.config\trace-paths" | Out-Null }
        $env:PHONESTICK_INSTANCE = "test"; $env:PHONESTICK_TEST_DELAY_MS = "$DelayMs"
        $tray = Start-Process "$copy\Phonestick.exe" -ArgumentList "--open" -PassThru
        Remove-Item Env:PHONESTICK_INSTANCE, Env:PHONESTICK_TEST_DELAY_MS
        $sw.Restart()
        while (-not (Test-Path "$Drive\") -and $sw.Elapsed.TotalMinutes -lt 4) { Start-Sleep 1 }
        if (-not (Test-Path "$Drive\")) { throw "$Drive did not mount (log: $copy\Phonestick.config)" }
        "mounted $Drive in $([int]$sw.Elapsed.TotalSeconds) s"
        Start-Sleep 3

        & "$PSScriptRoot\run.ps1" -Drive $Drive -AdbPort $port -Serial $serial -Suites $Suites -BigMB $BigMB
        $r = Get-Content (Join-Path $work "results.jsonl") | ConvertFrom-Json
        $res.Passed = ($r | Where-Object Passed -ne $null | Measure-Object -Property Passed -Sum).Sum
        $res.Failed = ($r | Where-Object Failed -ne $null | Measure-Object -Property Failed -Sum).Sum
        $res.Failures = (($r | Where-Object Failures | ForEach-Object { "$($_.Suite): $($_.Failures)" }) -join " | ")
        $res.Times = ($r | Where-Object Suite -eq "speed-times").Times
    }
    catch { $res.Failures = "ERROR: $($_.Exception.Message)"; $res.Failed++; "ERROR: $($_.Exception.Message)" }
    finally {
        if ($tray -and -not $tray.HasExited) { Stop-Process -Id $tray.Id -Force; Start-Sleep 2 }
        Adb -s $serial emu kill | Out-Null
        if (-not $emu.WaitForExit(30000)) { Stop-Process -Id $emu.Id -Force }
        Adb kill-server | Out-Null
        Start-Sleep 2
    }
    $summary += [pscustomobject]$res
}
""
$summary | Format-Table Avd, Android, Unit, Passed, Failed, Failures -AutoSize -Wrap
$summary | ConvertTo-Json -Depth 4 | Set-Content -Encoding utf8 (Join-Path $work "emulators.json")
"details: $(Join-Path $work 'emulators.json')"
if ($summary | Where-Object { $_.Failed -or $_.Unit -eq "FAIL" }) { exit 1 }
