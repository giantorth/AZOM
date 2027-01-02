# Prints the plugin's AssemblyName from the repo-root csproj: MozaPlugin on 1.x,
# AzomPlugin from 2.0. Workflows derive the DLL and ZIP names from it so the
# workflow files stay identical across branches (PR runs read build.yml from the
# merge ref). With -Output, also sets the step output `name`.
param([switch] $Output)

$ErrorActionPreference = 'Stop'
$root = Resolve-Path (Join-Path $PSScriptRoot '../..')
$csproj = @(Get-ChildItem -Path $root -Filter *.csproj -File)
if ($csproj.Count -ne 1) { throw "expected one csproj in $root, found $($csproj.Count)" }
$m = Select-String -Path $csproj[0].FullName -Pattern '<AssemblyName>([A-Za-z][A-Za-z0-9]*)</AssemblyName>' |
     Select-Object -First 1
if (-not $m) { throw "no AssemblyName in $($csproj[0].Name)" }
$name = $m.Matches[0].Groups[1].Value
if ($Output) { "name=$name" >> $env:GITHUB_OUTPUT }
$name
