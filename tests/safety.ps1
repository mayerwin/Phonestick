param([string]$Drive = "P:", [int]$AdbPort = 5038, [string]$Serial = "")
# Writes at least as safe as a USB stick: copies, edits and cut-offs against a mounted drive.
# Works in Download\phonestick-test on the phone, removed at the end. Cuts the phone side
# several times: Phonestick must bring the drive back by itself each time.
. "$PSScriptRoot\lib.ps1"
Clear-TestFolder # what a stopped run left
$T = "Download/phonestick-test"; $D = "$Drive\Download\phonestick-test"
New-Item -ItemType Directory -Force $D | Out-Null
$a = New-RandomBytes 30 1; [IO.File]::WriteAllBytes("$Work\a.bin", $a)

"1. copy: complete on the phone when the copy returns, no temporary file left"
Copy-Item "$Work\a.bin" "$D\a.bin"
Start-Sleep -Milliseconds 500 # the close reaches the phone just after Windows' copy returns
Check "copied file identical" ((Wait-PhoneMd5 "$T/a.bin" (Get-Md5Bytes $a)) -eq (Get-Md5Bytes $a))
Start-Sleep 1; Check "no temporary file" ((Get-TempCount $T) -eq "0")

"2. edit in place, then read it back through the drive"
$s = [IO.File]::Open("$D\a.bin", "Open", "ReadWrite"); $null = $s.Seek(3MB, "Begin"); $s.Write([byte[]](7,7,7,7), 0, 4); $s.Close()
[Array]::Copy([byte[]](7,7,7,7), 0, $a, 3MB, 4)
Check "edit on the phone" ((Wait-PhoneMd5 "$T/a.bin" (Get-Md5Bytes $a)) -eq (Get-Md5Bytes $a))
Check "edit read back" ((Get-Md5Bytes ([IO.File]::ReadAllBytes("$D\a.bin"))) -eq (Get-Md5Bytes $a))

"3. a reader open while another handle edits sees the edit (like a USB stick)"
$r = [IO.File]::Open("$D\a.bin", "Open", "Read", "ReadWrite"); $buf = New-Object byte[] 65536; $null = $r.Read($buf, 0, 65536)
$w = [IO.File]::Open("$D\a.bin", "Open", "Write", "ReadWrite"); $null = $w.Seek(100000, "Begin"); $w.Write([byte[]](9,9,9), 0, 3); $w.Close()
$null = $r.Seek(100000, "Begin"); $x = New-Object byte[] 3; $null = $r.Read($x, 0, 3); $r.Close()
Check "reader sees the new bytes" (($x -join ',') -eq '9,9,9')
[Array]::Copy([byte[]](9,9,9), 0, $a, 100000, 3)

"4. copy cut off midway: an error, no damaged file, no temporary file"
$null = New-RandomFile "$Work\big.bin" 150 2
$job = Start-Job { param($s, $d) try { Copy-Item $s $d -ErrorAction Stop; "copied" } catch { "error: " + $_.Exception.Message } } -ArgumentList "$Work\big.bin", "$D\big.bin"
Start-Sleep -Milliseconds 1500
Stop-PhoneServer
$res = Receive-Job $job -Wait; Remove-Job $job
"     (the copy said: $res)"
Check "copy reported an error" ($res -like "error*")
Start-Sleep 2
Check "no half-written file on the phone" ((Get-PhoneMd5 "$T/big.bin") -eq "(missing)")
Check "no temporary file" ((Get-TempCount $T) -eq "0")
Wait-Reconnect

"5. edit cut off before its close: the file stays as before"
$before = Get-PhoneMd5 "$T/a.bin"
$w = [IO.File]::Open("$D\a.bin", "Open", "ReadWrite"); $null = $w.Seek(5MB, "Begin"); $w.Write((New-RandomBytes 1 3), 0, 1MB); $w.Flush()
Stop-PhoneServer
Start-Sleep 2 # a dropped link: no close ever arrives
try { $w.Close() } catch {}
Check "file unchanged" ((Get-PhoneMd5 "$T/a.bin") -eq $before)
Check "no temporary file" ((Get-TempCount $T) -eq "0")
Wait-Reconnect

"6. new file fully written, then the phone side killed outright before the close: kept at the next connect"
$c = New-RandomBytes 8 4; $w = [IO.File]::Open("$D\c.bin", "CreateNew", "Write"); $w.SetLength($c.Length); $w.Write($c, 0, $c.Length); $w.Flush()
Start-Sleep 1
Stop-PhoneServer -Hard
try { $w.Close() } catch {}
Start-Sleep 2
Wait-Reconnect
Check "complete file put in place" ((Get-PhoneMd5 "$T/c.bin") -eq (Get-Md5Bytes $c))
Check "no temporary file" ((Get-TempCount $T) -eq "0")

"7. a file added on the phone shows on the PC at once"
$null = Get-ChildItem $D
Sh "echo hi > '$Root/$T/new.txt'" | Out-Null
$sw = [Diagnostics.Stopwatch]::StartNew(); $seen = $false
while ($sw.ElapsedMilliseconds -lt 10000) { if (Get-ChildItem $D -Filter "new.txt") { $seen = $true; break }; Start-Sleep -Milliseconds 200 }
Check "seen after $($sw.ElapsedMilliseconds) ms" $seen
Sh "rm '$Root/$T/new.txt'" | Out-Null
$sw.Restart(); $gone = $false
while ($sw.ElapsedMilliseconds -lt 10000) { if (-not (Get-ChildItem $D -Filter "new.txt")) { $gone = $true; break }; Start-Sleep -Milliseconds 200 }
Check "removal seen after $($sw.ElapsedMilliseconds) ms" $gone

"8. rename and delete through the drive"
Rename-Item "$D\a.bin" "a2.bin"
Check "renamed on the phone" ((Get-PhoneMd5 "$T/a2.bin") -eq (Get-Md5Bytes $a))
[IO.File]::Delete("$D\a2.bin"); [IO.File]::Delete("$D\c.bin")
Check "deleted on the phone" (((Get-PhoneMd5 "$T/a2.bin") -eq "(missing)") -and ((Get-PhoneMd5 "$T/c.bin") -eq "(missing)"))

"9. big file (over 256 MB) edited in place, cut off before its close: put back as it was"
$bigMd5 = New-RandomFile "$Work\huge.bin" 300 5
Copy-Item "$Work\huge.bin" "$D\huge.bin"; Start-Sleep 1
Check "300 MB copy identical" ((Wait-PhoneMd5 "$T/huge.bin" $bigMd5 60000) -eq $bigMd5)
$w = [IO.File]::Open("$D\huge.bin", "Open", "ReadWrite"); $null = $w.Seek(100MB, "Begin"); $w.Write((New-RandomBytes 2 6), 0, 2MB)
$w.SetLength(200MB); $w.Flush()
Stop-PhoneServer
Start-Sleep 2; try { $w.Close() } catch {}
Check "file as before (cut off: old bytes and size back)" ((Get-PhoneMd5 "$T/huge.bin") -eq $bigMd5)
Wait-Reconnect
$w = [IO.File]::Open("$D\huge.bin", "Open", "ReadWrite"); $null = $w.Seek(250MB, "Begin"); $w.Write((New-RandomBytes 1 7), 0, 1MB); $w.Flush()
Stop-PhoneServer -Hard
Start-Sleep 2; try { $w.Close() } catch {}
Wait-Reconnect
Check "file as before (server killed outright: undone at the next connect)" ((Get-PhoneMd5 "$T/huge.bin") -eq $bigMd5)
$w = [IO.File]::Open("$D\huge.bin", "Open", "ReadWrite"); $null = $w.Seek(10MB, "Begin"); $w.Write([byte[]](1,2,3), 0, 3); $w.Close()
$sw = [Diagnostics.Stopwatch]::StartNew(); while ((Get-PhoneMd5 "$T/huge.bin") -eq $bigMd5 -and $sw.ElapsedMilliseconds -lt 15000) { Start-Sleep -Milliseconds 300 }
Check "a completed edit stays" ((Get-PhoneMd5 "$T/huge.bin") -ne $bigMd5)
# (Windows returns from the close before it reaches the phone, which then drops the undo log.)
$sw = [Diagnostics.Stopwatch]::StartNew()
while (($undo = (Sh "ls /data/local/tmp/phonestick-journal 2>/dev/null | grep -c undo-").Trim()) -ne "0" -and $sw.ElapsedMilliseconds -lt 10000) { Start-Sleep -Milliseconds 300 }
Check "no undo log left ($undo)" ($undo -eq "0")
if ($undo -ne "0") { "     " + (Sh "ls -la /data/local/tmp/phonestick-journal; cat /data/local/tmp/phonestick-journal/*.jsonl | tail -5") }

"10. a file open for reading, edited and cut off: put back as it was"
$before = Get-PhoneMd5 "$T/huge.bin"
$r = [IO.File]::Open("$D\huge.bin", "Open", "Read", "ReadWrite"); $null = $r.Read((New-Object byte[] 4096), 0, 4096)
$w = [IO.File]::Open("$D\huge.bin", "Open", "Write", "ReadWrite"); $null = $w.Seek(1MB, "Begin"); $w.Write((New-RandomBytes 1 8), 0, 1MB); $w.Flush()
Stop-PhoneServer
Start-Sleep 2; try { $w.Close() } catch {}; try { $r.Close() } catch {}
Check "file as before" ((Get-PhoneMd5 "$T/huge.bin") -eq $before)
Wait-Reconnect

"11. the link stalls (open, but nothing comes): the drive ends and comes back by itself"
# The phone's file server is frozen (SIGSTOP), like a Wi-Fi link that stops carrying anything.
$frozen = (Sh "pgrep -f 'psftp $Root' | head -1").Trim()
Sh "kill -STOP $frozen" | Out-Null
$job = Start-Job { param($d) try { Get-ChildItem "$d\never-listed-$(Get-Random)" -ErrorAction Stop | Out-Null } catch {} } -ArgumentList $D
$sw = [Diagnostics.Stopwatch]::StartNew()
while ((Test-Path "$Drive\") -and $sw.ElapsedMilliseconds -lt 60000) { Start-Sleep -Milliseconds 500 }
Check "the drive ended" ($sw.ElapsedMilliseconds -lt 60000)
Sh "kill -CONT $frozen; kill -9 $frozen" | Out-Null
Check "it came back by itself" (Wait-Drive 90000)
$null = Wait-Job $job -Timeout 30; Remove-Job $job -Force

Sh "rm -rf '$Root/$T'" | Out-Null
Remove-Item "$Work\*.bin" -ErrorAction SilentlyContinue
Show-Result "safety"
