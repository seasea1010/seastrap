<#
.SYNOPSIS
    Appends the managed Tide executable to the native launcher as
    an overlay, producing the shipped Tide.exe.

.DESCRIPTION
    Layout: [launcher PE][managed payload][56-byte footer]
    Footer (little-endian):
        char     magic[8]   "TIDEOVL1"
        uint64_t offset     file offset of the payload
        uint64_t length     payload length in bytes
        uint8_t  sha256[32] SHA-256 of the payload

    The launcher locates the footer immediately before the
    Authenticode certificate table, so signing MUST happen after
    this script runs (signtool appends the certificate after the
    footer; the signature then covers launcher + payload + footer).

.EXAMPLE
    .\Launcher\Append-Overlay.ps1 -Launcher .\Launcher\TideLauncher.exe `
        -Payload .\Seastrap\bin\Release\net11.0-windows\win-x64\publish\Tide.exe `
        -Output .\Tide.exe
#>
[CmdletBinding()]
param(
    [Parameter(Mandatory = $true)][string]$Launcher,
    [Parameter(Mandatory = $true)][string]$Payload,
    [Parameter(Mandatory = $true)][string]$Output
)

$ErrorActionPreference = 'Stop'

$launcherBytes = [IO.File]::ReadAllBytes((Resolve-Path $Launcher))
$payloadBytes = [IO.File]::ReadAllBytes((Resolve-Path $Payload))

if ($payloadBytes.Length -eq 0) { throw "Payload is empty: $Payload" }

$sha = [Security.Cryptography.SHA256]::Create()
try {
    $hash = $sha.ComputeHash($payloadBytes)
} finally {
    $sha.Dispose()
}

$footer = [IO.MemoryStream]::new()
$writer = [IO.BinaryWriter]::new($footer)
$writer.Write([Text.Encoding]::ASCII.GetBytes('TIDEOVL1'))
$writer.Write([uint64]$launcherBytes.Length)
$writer.Write([uint64]$payloadBytes.Length)
$writer.Write($hash)
$writer.Flush()
$footerBytes = $footer.ToArray()
$writer.Dispose()
$footer.Dispose()

if ($footerBytes.Length -ne 56) { throw "Footer must be 56 bytes, got $($footerBytes.Length)" }

$outputFull = [IO.Path]::GetFullPath($Output)
$stream = [IO.File]::Create($outputFull)
try {
    $stream.Write($launcherBytes, 0, $launcherBytes.Length)
    $stream.Write($payloadBytes, 0, $payloadBytes.Length)
    $stream.Write($footerBytes, 0, $footerBytes.Length)
} finally {
    $stream.Dispose()
}

$hashHex = [Convert]::ToHexString($hash).ToLowerInvariant()
Write-Host "Wrote $outputFull ($($launcherBytes.Length + $payloadBytes.Length + 56) bytes, payload SHA-256 $hashHex)"
