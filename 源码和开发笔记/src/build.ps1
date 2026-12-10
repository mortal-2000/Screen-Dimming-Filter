param(
    [switch]$KeepFat,
    [string]$OutDir
)

$ErrorActionPreference = 'Stop'

# Build the layered screen dimmer with the .NET Framework compiler that ships with
# Windows. No Visual Studio / .NET SDK required.
#
# ASCII only: PowerShell 5.1 reads a BOM-less .ps1 as ANSI and would mangle any CJK
# here, so every CJK name is spelled in code points below.

$here = Split-Path -Parent $MyInvocation.MyCommand.Path   # <repo>\src
$root = Split-Path -Parent $here                          # <repo>

# Build artefacts go to <repo>\obj and <repo>\dist; both are git-ignored.
$dist = if ($OutDir) { [System.IO.Path]::GetFullPath($OutDir) } else { Join-Path $root 'dist' }
$obj = Join-Path $root 'obj'
New-Item -ItemType Directory -Force -Path $dist | Out-Null
New-Item -ItemType Directory -Force -Path $obj | Out-Null

$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe' }
if (-not (Test-Path $csc)) { throw 'csc.exe not found' }

# "screen dimmer filter" as code points, so this file stays ASCII.
$name = (-join ([char]0x5C4F, [char]0x5E55, [char]0x53D8, [char]0x6697, [char]0x6EE4, [char]0x955C)) + '.exe'
$target = Join-Path $dist $name
$fatTarget = Join-Path $dist ([System.IO.Path]::GetFileNameWithoutExtension($name) + '.fat.exe')

# Two passes: build without an icon, let the program draw the .ico itself, then
# rebuild with it embedded. Nothing in the tree is a picture, the ico is generated.
$sources = @(Get-ChildItem -Path (Join-Path $here '*.cs') | Sort-Object Name | ForEach-Object { $_.FullName })
if ($sources.Count -eq 0) { throw 'no sources' }
$packer = Join-Path $here 'pack\Pack.cs'
if (-not (Test-Path $packer)) { throw 'pack\Pack.cs missing' }

# Help text lives in src\ as a plain text file and is embedded as a resource.
$helpName = (-join ([char]0x8BF4, [char]0x660E, [char]0x6587, [char]0x672C)) + '.txt'
$help = Join-Path $here $helpName
if (-not (Test-Path -LiteralPath $help -PathType Leaf)) { throw ($helpName + ' missing') }

# Build artefacts live in obj\: on some boxes a freshly compiled exe gets
# UnauthorizedAccessException when it writes into %TEMP%, but the project tree is fine.
$icon = Join-Path $obj 'screen_dimmer_icon.ico'
$seed = Join-Path $obj 'screen_dimmer_seed.exe'
$payload = Join-Path $obj 'screen_dimmer_payload.bin'
$refs = @('/reference:System.dll', '/reference:System.Drawing.dll', '/reference:System.Windows.Forms.dll')

Write-Host ("csc  : " + $csc)
Write-Host ("src  : " + $sources.Count + " files")
foreach ($s in $sources) { Write-Host ("       " + (Split-Path -Leaf $s)) }

function Compile([string]$out, [string[]]$extra, [string[]]$src) {
    if ($env:SCREEN_DIMMER_SHOW_ARGS) {
        Write-Host ('ARG extra=' + ($extra -join ' | '))
        Write-Host ('ARG out=' + $out)
    }
    & $csc /nologo /target:winexe /optimize+ /platform:anycpu /out:$out @extra @refs @src
    if ($LASTEXITCODE -ne 0) { throw ("csc failed: " + $LASTEXITCODE) }
}

Compile $seed @("/resource:$help,ScreenDimmer.HelpText") $sources

if (Test-Path $icon) { Remove-Item -LiteralPath $icon -Force }
# winexe never blocks the caller, so wait on the process explicitly.
# Use ProcessStartInfo with UseShellExecute=false: ShellExecute would raise the
# "unknown publisher" warning for a freshly built unsigned exe in %TEMP%.
$psi = New-Object System.Diagnostics.ProcessStartInfo
$psi.FileName = $seed
$psi.Arguments = '--write-icon "' + $icon + '"'
$psi.UseShellExecute = $false
$psi.CreateNoWindow = $true
$writer = [System.Diagnostics.Process]::Start($psi)
$writer.WaitForExit()
if (-not (Test-Path $icon)) { throw ('icon was not generated (exit ' + $writer.ExitCode + ')') }

# ---- pack ---------------------------------------------------------------
# The program is ~125KB of IL; deflate brings it to ~46%. Ship a small stub that
# unpacks it in memory, so the single exe stays around 110KB.
if (Test-Path $payload) { Remove-Item -LiteralPath $payload -Force }
$in = [System.IO.File]::OpenRead($seed)
$out = [System.IO.File]::Create($payload)
$zip = New-Object System.IO.Compression.DeflateStream($out, [System.IO.Compression.CompressionMode]::Compress)
try { $in.CopyTo($zip) } finally { $zip.Dispose(); $in.Dispose(); $out.Dispose() }

Compile $target @("/win32icon:$icon", "/resource:$payload,ScreenDimmer.Payload") @($packer)

if ($KeepFat) {
    Compile $fatTarget @("/win32icon:$icon", "/resource:$help,ScreenDimmer.HelpText") $sources
} elseif (Test-Path $fatTarget) {
    Remove-Item -LiteralPath $fatTarget -Force
}

Remove-Item -LiteralPath $seed -Force -ErrorAction SilentlyContinue

$info = Get-Item $target
Write-Host ("icon : " + (Get-Item $icon).Length.ToString('N0') + " bytes")
Write-Host ("pack : " + (Get-Item $payload).Length.ToString('N0') + " bytes (deflate)")
Write-Host ("out  : " + $info.FullName)
Write-Host ("size : " + $info.Length.ToString('N0') + " bytes")
if ($info.Length -ge 130000) { Write-Host ("WARN : over 130KB (" + $info.Length + ")") }
