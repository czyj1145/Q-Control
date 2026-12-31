param(
    [Parameter(Mandatory = $true)][string]$Source,
    [Parameter(Mandatory = $true)][string]$Destination
)

$ErrorActionPreference = 'Stop'
$src = (Resolve-Path -LiteralPath $Source).Path
$dir = Split-Path -Parent $Destination
if (-not (Test-Path -LiteralPath $dir)) { New-Item -ItemType Directory -Force -Path $dir | Out-Null }

$bytes = [System.IO.File]::ReadAllBytes($src)
$ms = New-Object System.IO.MemoryStream
$gz = New-Object System.IO.Compression.GZipStream($ms, [System.IO.Compression.CompressionLevel]::Optimal, $true)
try { $gz.Write($bytes, 0, $bytes.Length) } finally { $gz.Dispose() }
$out = $ms.ToArray()
$ms.Dispose()
[System.IO.File]::WriteAllBytes($Destination, $out)
