<#
.SYNOPSIS
  Packs a recipe folder into a single <id>-<version>.recipe file to send to a player.
.EXAMPLE
  .\tools\pack-recipe.ps1 recipes\sample-hello
#>
param(
    [Parameter(Mandatory)] [string] $RecipeDir,
    [string] $OutDir = (Join-Path (Split-Path $PSScriptRoot -Parent) 'dist\recipes')
)
$ErrorActionPreference = 'Stop'
Add-Type -AssemblyName System.IO.Compression.FileSystem

$dir = (Resolve-Path $RecipeDir).Path
$json = Get-Content (Join-Path $dir 'recipe.json') -Raw
$id = [regex]::Match($json, '"id"\s*:\s*"([^"]+)"').Groups[1].Value
$version = [regex]::Match($json, '"version"\s*:\s*"([^"]+)"').Groups[1].Value
if (-not $id -or -not $version) { throw "Couldn't read id/version from recipe.json" }

New-Item -ItemType Directory -Force $OutDir | Out-Null
$out = Join-Path (Resolve-Path $OutDir).Path "$id-$version.recipe"
if (Test-Path $out) { Remove-Item $out }
[System.IO.Compression.ZipFile]::CreateFromDirectory($dir, $out)
Write-Output "Packed $out"
