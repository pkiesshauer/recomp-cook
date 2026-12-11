<#
.SYNOPSIS
  Builds the single-file RecompCook.exe (no .NET install needed) into dist\.
#>
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
dotnet publish "$root\src\RecompCook\RecompCook.csproj" -c Release -r win-x64 --self-contained true `
    -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true `
    -o "$root\dist\app" -nologo
if ($LASTEXITCODE -ne 0) { throw "dotnet publish failed" }
Get-ChildItem "$root\dist\app" -Filter *.pdb | Remove-Item
Write-Output "Built $root\dist\app\RecompCook.exe"
