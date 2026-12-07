param([string]$Drive = "P:", [int]$AdbPort = 5038, [string]$Serial = "", [int]$FolderFiles = 1200)
# Times the everyday operations (writes results.jsonl next to the pass/fail results).
# Checks only that moves complete and lose nothing; the times are for comparing builds.
. "$PSScriptRoot\lib.ps1"
Clear-TestFolder # what a stopped run left
$T = "Download/phonestick-test"; $D = "$Drive\Download\phonestick-test"
New-Item -ItemType Directory -Force $D | Out-Null
$times = [ordered]@{}
function Time($name, $sb) { $ms = Measure-Ms $sb; $times[$name] = $ms; "  {0,-44} {1,7} ms" -f $name, $ms }

# A big folder made on the phone side (like DCIM\Camera): files of 200 KB to 3 MB.
Sh "mkdir -p '$Root/$T/big' && cd '$Root/$T/big' && i=0; while [ `$i -lt $FolderFiles ]; do head -c `$((200000 + (i * 7919) % 2800000)) /dev/urandom > IMG_`$i.jpg; i=`$((i+1)); done" | Out-Null
Start-Sleep 2
Time "big folder listing ($FolderFiles files), first" { Get-ChildItem "$D\big" }
Time "big folder listing, again" { Get-ChildItem "$D\big" }
$files = Get-ChildItem "$D\big" | Select-Object -First 20
Time "details of 20 files" { foreach ($f in $files) { $null = Get-Item -LiteralPath $f.FullName } }
Time "first 64 KB of 20 files (thumbnails)" { foreach ($f in $files) { $s = [IO.File]::OpenRead($f.FullName); $b = New-Object byte[] 65536; $null = $s.Read($b, 0, 65536); $s.Close() } }

$src = "$Work\speed.bin"; $null = New-RandomFile $src 100 5
Time "copy 100 MB to the phone" { Copy-Item $src "$D\speed.bin" }
Time "copy 100 MB to the PC" { Copy-Item "$D\speed.bin" "$Work\speed2.bin" }
Remove-Item "$D\speed.bin", $src, "$Work\speed2.bin"

$many = "$Work\many"; Remove-Item -Recurse -Force $many -ErrorAction SilentlyContinue; New-Item -ItemType Directory $many | Out-Null
1..20 | ForEach-Object { [IO.File]::WriteAllBytes("$many\p$_.jpg", (New-Object byte[] 200KB)) }
Time "copy 20 photos (200 KB) into the big folder" { Copy-Item "$many\*" "$D\big" }
Time "big folder listing after that copy" { Get-ChildItem "$D\big" }
Remove-Item "$D\big\p*.jpg"; Remove-Item -Recurse $many
# Many small files, as Explorer copies them (one after another): to the phone, back, deleted.
$few = "$Work\few"; Remove-Item -Recurse -Force $few, "$Work\fewback" -ErrorAction SilentlyContinue; New-Item -ItemType Directory $few | Out-Null
$r = New-Object Random 9; 1..50 | ForEach-Object { $b = New-Object byte[] (1000 + $r.Next(20000)); $r.NextBytes($b); [IO.File]::WriteAllBytes("$few\f$_.txt", $b) }
Time "copy 50 small files to the phone" { Copy-Item -Recurse $few "$D\few" }
Time "copy them back to the PC" { Copy-Item -Recurse "$D\few" "$Work\fewback" }
$same = 0; Get-ChildItem $few | ForEach-Object { if ((Get-FileHash $_.FullName).Hash -eq (Get-FileHash "$Work\fewback\$($_.Name)").Hash) { $same++ } }
Check "50 small files identical after the round trip" ($same -eq 50)
Time "delete them on the phone" { Remove-Item -Recurse "$D\few" }
Check "deleted on the phone" ((Sh "[ -e '$Root/$T/few' ] && echo yes || echo no").Trim() -eq "no")
Remove-Item -Recurse $few, "$Work\fewback"

$small = "$D\small"; New-Item -ItemType Directory -Force $small | Out-Null
$b = New-Object byte[] 300KB; (New-Object Random 1).NextBytes($b)
Time "write a 300 KB file" { [IO.File]::WriteAllBytes("$small\a.jpg", $b) }
Time "read a 300 KB file" { [IO.File]::ReadAllBytes("$small\a.jpg") }
Time "delete a file" { Remove-Item "$small\a.jpg" }
Time "big folder listing after a delete elsewhere" { Get-ChildItem "$D\big" }

# Explorer-style moves (Shell.Application, no progress window): out of the big folder, to the PC.
$dst = "$Work\moved"; Remove-Item -Recurse -Force $dst -ErrorAction SilentlyContinue; New-Item -ItemType Directory $dst | Out-Null
$sh = New-Object -ComObject Shell.Application
# (In a Windows wildcard "?" also matches nothing, so the checks use a regular expression.)
$items = $sh.NameSpace("$D\big").Items(); $items.Filter(0x40, "IMG_1?.jpg"); $moved = '^IMG_1\d\.jpg$'
$want = @($items).Count
Time "move $want files out of the big folder" {
    $sh.NameSpace($dst).MoveHere($items, 4 + 16 + 1024)
    $sw = [Diagnostics.Stopwatch]::StartNew()
    while (@(Get-ChildItem "$D\big" | Where-Object Name -match $moved).Count -gt 0 -and $sw.ElapsedMilliseconds -lt 120000) { Start-Sleep -Milliseconds 100 }
}
Check "move left nothing behind" (@(Get-ChildItem "$D\big" | Where-Object Name -match $moved).Count -eq 0)
Check "all $want on the PC" ((Get-ChildItem $dst).Count -eq $want)
Time "big folder listing right after the move" { Get-ChildItem "$D\big" }
Check "listing has the rest" ((Get-ChildItem "$D\big").Count -eq $FolderFiles - $want)
Remove-Item -Recurse $dst

Sh "rm -rf '$Root/$T'" | Out-Null
[pscustomobject]@{ Suite = "speed-times"; Times = $times } | ConvertTo-Json -Compress | Out-File -Append -Encoding utf8 (Join-Path $Work "results.jsonl")
Show-Result "speed"
