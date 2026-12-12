<#
.SYNOPSIS
  Makes a launcher package (Quiver) from a recipe: Recomp Cook, the .recipe and a recomplauncher.json.
  It holds no game code; the launcher has Recomp Cook build the game from the player's own disc.
.EXAMPLE
  .\tools\pack-quiver.ps1 recipes\warriors-orochi -GameFolder "Warriors Orochi"
  -GameFolder is the folder the recipe's build.sh makes in the output folder.
#>
param(
    [Parameter(Mandatory)][string] $Recipe,
    [Parameter(Mandatory)][string] $GameFolder,
    [string] $OutDir = ''
)
$ErrorActionPreference = 'Stop'
$root = Split-Path $PSScriptRoot -Parent
if (-not $OutDir) { $OutDir = Join-Path $root 'dist\quiver' }
$Recipe = (Resolve-Path $Recipe).Path
$app = Join-Path $root 'dist\app\RecompCook.exe'
if (-not (Test-Path $app)) { throw "Build the app first: tools\publish.ps1" }
& (Join-Path $PSScriptRoot 'pack-recipe.ps1') $Recipe

# PowerShell 5.1's JSON reader doesn't take the // comments recipes may have.
$json = ((Get-Content "$Recipe\recipe.json" -Encoding UTF8) -notmatch '^\s*//') -join "`n"
$r = $json | ConvertFrom-Json
# The first input is picked as a file; any others must be optional, and Recomp Cook looks for them next to it.
$extra = @($r.inputs | Select-Object -Skip 1)
# Quiver passes only the first file. Others are found next to it when the build looks for them there.
if ($r.inputs[0].pick -ne 'file' -or @($extra | Where-Object { $_.required -ne $false -and $_.pick -ne 'file' }).Count -gt 0) { throw 'Only recipes whose first input is picked as a file, with any others optional or picked as files, are supported so far.' }
$in = $r.inputs[0]
$file = "$($r.id)-$($r.version).recipe"

# The recipe's file describes the finished game folder; here that is one level down, and there is a build before it.
$m = (Get-Content "$Recipe\recomplauncher.json" -Raw -Encoding UTF8).Replace('{install}/', "{install}/$GameFolder/") | ConvertFrom-Json
$program = "$GameFolder/$($m.start.program[0])"
$m.start.program = @($program)
$types = @($in.match | ForEach-Object { [IO.Path]::GetExtension($_).TrimStart('.') } | Where-Object { $_ } | Select-Object -Unique)
$help = $in.description
foreach ($x in @($extra | Where-Object { -not $_.when })) { $help += " Optional, in the same folder: $($x.label)." }
$m | Add-Member inputs @(@{ id = 'game'; label = $in.label; help = $help; formats = @(@{ type = 'file'; extensions = $types }) })
$m | Add-Member prepare ([ordered]@{
    program = @('RecompCook.exe')
    args    = @('--run', "{install}/$file", '--input', '{input:game}', '--output', '{install}', '--launcher')
    label   = "building the game from your disc$(if (-not $r.direct) { ' with Docker Desktop' }) (10 minutes or more the first time)"
    done    = @("{install}/$program")
})

$stage = Join-Path $OutDir "$($r.id)-$($r.version)"
if (Test-Path $stage) { Remove-Item -Recurse -Force $stage }
New-Item -ItemType Directory -Force $stage | Out-Null
Copy-Item $app, (Join-Path $root "dist\recipes\$file") $stage
[IO.File]::WriteAllText("$stage\recomplauncher.json", ($m | ConvertTo-Json -Depth 12), (New-Object Text.UTF8Encoding($false)))
# Launchers read the system from a release file's name.
$zip = "$stage-windows-x64.zip"
Compress-Archive "$stage\*" $zip -Force
Write-Output "Packed $zip"
