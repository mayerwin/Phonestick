param([string]$Drive = "P:", [int]$AdbPort = 5038, [string]$Serial = "", [int]$BigMB = 2048, [int]$SmallFiles = 2000)
# Harder cases: a multi-GB copy both ways, thousands of small files, names Windows and
# Android spell differently, deep folders, and a folder moved and deleted whole.
. "$PSScriptRoot\lib.ps1"
Sh "rm -rf '$Root/Download/phonestick-test'" | Out-Null # what a stopped run left
$T = "Download/phonestick-test"; $D = "$Drive\Download\phonestick-test"
New-Item -ItemType Directory -Force $D | Out-Null

"1. $BigMB MB file to the phone and back"
$md5 = New-RandomFile "$Work\big.bin" $BigMB 21
$ms = Measure-Ms { Copy-Item "$Work\big.bin" "$D\big.bin" }
"     to the phone: $ms ms ($([int]($BigMB * 1000 / [Math]::Max(1, $ms))) MB/s)"
Check "identical on the phone" ((Wait-PhoneMd5 "$T/big.bin" $md5 60000) -eq $md5)
Remove-Item "$Work\big.bin"
$ms = Measure-Ms { Copy-Item "$D\big.bin" "$Work\big2.bin" }
"     back to the PC: $ms ms ($([int]($BigMB * 1000 / [Math]::Max(1, $ms))) MB/s)"
Check "identical back on the PC" ((Get-Md5File "$Work\big2.bin") -eq $md5)
Remove-Item "$Work\big2.bin", "$D\big.bin"

"2. $SmallFiles small files in one folder (copy, list, read back, delete)"
$src = "$Work\small"; Remove-Item -Recurse -Force $src -ErrorAction SilentlyContinue; New-Item -ItemType Directory $src | Out-Null
$rnd = New-Object Random 22; $sums = @{}
for ($i = 0; $i -lt $SmallFiles; $i++) { $b = New-Object byte[] (1 + $rnd.Next(20000)); $rnd.NextBytes($b); $n = "s{0:D5}.dat" -f $i; [IO.File]::WriteAllBytes("$src\$n", $b); $sums[$n] = Get-Md5Bytes $b }
$ms = Measure-Ms { Copy-Item -Recurse $src "$D\small" }
"     copy: $ms ms ($([int]($ms / $SmallFiles)) ms a file)"
$ms = Measure-Ms { $script:list = Get-ChildItem "$D\small" }
"     listing: $ms ms"
Check "all $SmallFiles listed" ($list.Count -eq $SmallFiles)
$phone = @{}; foreach ($l in (Sh "cd '$Root/$T/small' && md5sum *") -split "`n") { if ($l -match '^([0-9a-f]{32})\s+(\S+)') { $phone[$Matches[2]] = $Matches[1] } }
$same = 0; foreach ($k in $sums.Keys) { if ($phone[$k] -eq $sums[$k]) { $same++ } }
Check "all identical on the phone ($same)" ($same -eq $SmallFiles)
$pick = $sums.Keys | Get-Random -Count 50 -SetSeed 1; $back = 0
foreach ($k in $pick) { if ((Get-Md5Bytes ([IO.File]::ReadAllBytes("$D\small\$k"))) -eq $sums[$k]) { $back++ } }
Check "50 read back identical" ($back -eq 50)
$ms = Measure-Ms { Remove-Item -Recurse "$D\small" }
"     delete: $ms ms"
Check "folder gone on the phone" ((Sh "[ -e '$Root/$T/small' ] && echo yes || echo no").Trim() -eq "no")
Remove-Item -Recurse $src

"3. names: accents, emoji, spaces, dots, long names, case"
$names = @(
    ("Caf" + [char]0xE9 + " cr" + [char]0xE8 + "me.txt"),
    ("photo " + [char]::ConvertFromUtf32(0x1F334) + [char]::ConvertFromUtf32(0x1F30A) + ".txt"),
    ([string][char]0x4E2D + [char]0x6587 + " " + [char]0x0444 + [char]0x0430 + [char]0x0439 + [char]0x043B + ".txt"),
    "  leading spaces.txt", "many.dots.in.name.txt", "UPPER and lower.TXT",
    ("x" * 200 + ".txt"),
    ("e" + [char]0x0301 + " combining.txt")
)
$i = 0
foreach ($n in $names) {
    $i++; $b = [Text.Encoding]::UTF8.GetBytes("content $i")
    try { [IO.File]::WriteAllBytes("$D\$n", $b); $back = [IO.File]::ReadAllBytes("$D\$n") } catch { $back = $null }
    $listed = [bool](Get-ChildItem -LiteralPath $D | Where-Object { $_.Name -ceq $n })
    Check ("name {0} written, listed, read back" -f $i) ($back -and (Get-Md5Bytes $back) -eq (Get-Md5Bytes $b) -and $listed)
    try { Remove-Item -LiteralPath "$D\$n" -ErrorAction Stop } catch {}
}

"4. deep folders, then a folder moved and deleted whole"
$deep = "$D\deep" + ("\level" * 12)
New-Item -ItemType Directory -Force $deep | Out-Null
[IO.File]::WriteAllText("$deep\leaf.txt", "leaf")
Check "deep file there" ((Sh "cat '$Root/$T/deep$('/level' * 12)/leaf.txt'").Trim() -eq "leaf")
Rename-Item "$D\deep" "deep2"
Check "moved folder keeps its files" ([IO.File]::ReadAllText("$D\deep2" + ("\level" * 12) + "\leaf.txt") -eq "leaf")
Remove-Item -Recurse "$D\deep2"
Check "deleted whole" (-not (Test-Path "$D\deep2"))

Sh "rm -rf '$Root/$T'" | Out-Null
Show-Result "stress"
