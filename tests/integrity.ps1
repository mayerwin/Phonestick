param([string]$Drive = "P:", [int]$AdbPort = 5038, [string]$Serial = "")
# Read-path integrity (read-ahead, files kept open, lazy opens, listings) against known bytes.
. "$PSScriptRoot\lib.ps1"
Sh "rm -rf '$Root/Download/phonestick-test'" | Out-Null # what a stopped run left
$D = "$Drive\Download\phonestick-test"; New-Item -ItemType Directory -Force $D | Out-Null
$f = "$D\integ.bin"
$data = New-Object byte[] (40MB); (New-Object Random 11).NextBytes($data); [IO.File]::WriteAllBytes($f, $data)
Start-Sleep 1
$rnd = New-Object Random 3
function Same($a, $aOff, $b, $bOff, $len) { for ($i = 0; $i -lt $len; $i += 4093) { if ($a[$aOff + $i] -ne $b[$bOff + $i]) { return $false } }; return $a[$aOff + $len - 1] -eq $b[$bOff + $len - 1] }
function Expect($name, $cond) { if ($cond) { $script:ok++ } else { $script:bad++; $script:failed += $name; "  FAIL  $name" } }
for ($round = 0; $round -lt 3; $round++) {
  $s = [IO.File]::OpenRead($f)
  # sequential 64 KB reads over 8 MB
  $buf = New-Object byte[] 65536; $pos = 0
  while ($pos -lt 8MB) { $r = $s.Read($buf, 0, 65536); Expect "sequential at $pos" (Same $buf 0 $data $pos $r); $pos += $r }
  # random jumps, odd sizes, some following on
  $prev = 0
  for ($i = 0; $i -lt 60; $i++) {
    $off = if ($i % 3 -eq 1) { $prev } else { [long]($rnd.NextDouble() * ($data.Length - 200000)) }
    $len = @(1, 777, 4096, 32768, 65536, 100000)[$rnd.Next(6)]
    $null = $s.Seek($off, "Begin"); $b = New-Object byte[] $len; $got = 0
    while ($got -lt $len) { $r = $s.Read($b, $got, $len - $got); if ($r -le 0) { break }; $got += $r }
    Expect "read at $off len $len" ($got -eq $len -and (Same $b 0 $data $off $len))
    $prev = $off + $len
  }
  # across the end of the file
  $null = $s.Seek($data.Length - 5000, "Begin"); $b = New-Object byte[] 10000; $got = $s.Read($b, 0, 10000); $more = $s.Read($b, $got, 10000 - $got)
  Expect "tail" ($got + $more -eq 5000 -and (Same $b 0 $data ($data.Length - 5000) 5000))
  $s.Close()
  # many quick open/close (kept-open and lazy opens)
  for ($i = 0; $i -lt 20; $i++) { $s = [IO.File]::OpenRead($f); $null = $s.Seek(1MB * $i, "Begin"); $b = New-Object byte[] 1000; $null = $s.Read($b, 0, 1000); $s.Close(); Expect "quick open $i" (Same $b 0 $data (1MB * $i) 1000) }
  Expect "size" ((Get-Item $f).Length -eq $data.Length)
  # change the file between rounds: what is read next must be the new content
  $patch = New-Object byte[] 300000; $rnd.NextBytes($patch); $at = 2MB + $round * 1MB
  $w = [IO.File]::Open($f, "Open", "Write"); $null = $w.Seek($at, "Begin"); $w.Write($patch, 0, $patch.Length); $w.Close()
  [Array]::Copy($patch, 0, $data, $at, $patch.Length)
  Start-Sleep -Milliseconds 300
}
$all = [IO.File]::ReadAllBytes($f)
Expect "whole file" ($all.Length -eq $data.Length -and (Same $all 0 $data 0 $data.Length))
[IO.File]::Delete($f)
Show-Result "integrity"
