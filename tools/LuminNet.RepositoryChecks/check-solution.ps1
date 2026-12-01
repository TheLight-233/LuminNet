[CmdletBinding()]
param()

Set-StrictMode -Version Latest
$ErrorActionPreference = 'Stop'

$root = (Resolve-Path -LiteralPath (Join-Path $PSScriptRoot '../..')).Path
$solution = Get-Content -LiteralPath (Join-Path $root 'LuminNet.sln') -Raw
$entries = @{}
$folders = @{}
$projectByPath = @{}
$folderType = '{2150E333-8FDC-42A3-9474-1A3956D46DE8}'

foreach ($match in [regex]::Matches($solution, '(?m)^Project\("(?<kind>\{[^}]+\})"\) = "(?<name>[^"]+)", "(?<path>[^"]+)", "(?<id>\{[^}]+\})"\r?$')) {
    $id = $match.Groups['id'].Value
    $name = $match.Groups['name'].Value
    $path = $match.Groups['path'].Value.Replace('\', '/')
    if ($entries.ContainsKey($id)) { throw "Duplicate solution ID: $id" }
    $entries[$id] = $name
    if ($match.Groups['kind'].Value -eq $folderType) {
        $folders[$id] = $name
    } elseif ($path.EndsWith('.csproj', [StringComparison]::OrdinalIgnoreCase)) {
        if ($projectByPath.ContainsKey($path)) { throw "Duplicate project path: $path" }
        if (!(Test-Path -LiteralPath (Join-Path $root $path) -PathType Leaf)) { throw "Missing solution project: $path" }
        $projectByPath[$path] = $id
    }
}

$parentById = @{}
$section = [regex]::Match($solution, '(?ms)GlobalSection\(NestedProjects\) = preSolution\s*(?<entries>.*?)\s*EndGlobalSection')
if (!$section.Success) { throw 'Missing solution folders and project nesting.' }
foreach ($match in [regex]::Matches($section.Groups['entries'].Value, '(?m)^[ \t]*(?<child>\{[^}]+\}) = (?<parent>\{[^}]+\})[ \t]*\r?$')) {
    $child = $match.Groups['child'].Value
    $parent = $match.Groups['parent'].Value
    if (!$entries.ContainsKey($child) -or !$folders.ContainsKey($parent) -or $parentById.ContainsKey($child)) {
        throw "Invalid solution nesting: $child -> $parent"
    }
    $parentById[$child] = $parent
}

function Get-RootFolder([string]$id) {
    $visited = [Collections.Generic.HashSet[string]]::new([StringComparer]::OrdinalIgnoreCase)
    while ($parentById.ContainsKey($id)) {
        if (!$visited.Add($id)) { throw "Cycle in solution folders at $id." }
        $id = $parentById[$id]
    }
    return $folders[$id]
}

$roles = @{ src = 'src'; tests = 'test'; benchmarks = 'benchmark'; samples = 'sample'; tools = 'tool' }
$roots = @($folders.Keys | Where-Object { !$parentById.ContainsKey($_) } | ForEach-Object { $folders[$_] })
foreach ($role in $roles.Values) {
    if ($role -cnotin $roots) { throw "Missing root solution folder: $role" }
}
foreach ($directory in $roles.Keys) {
    foreach ($file in Get-ChildItem -LiteralPath (Join-Path $root $directory) -Filter '*.csproj' -File -Recurse) {
        $relative = [IO.Path]::GetRelativePath($root, $file.FullName).Replace('\', '/')
        if ($relative -match '/(?:bin|obj)/') { continue }
        if (!$projectByPath.ContainsKey($relative)) { throw "Project is missing from the solution: $relative" }
        if ((Get-RootFolder $projectByPath[$relative]) -cne $roles[$directory]) {
            throw "$relative belongs in the '$($roles[$directory])' solution folder."
        }
    }
}

Write-Output "Verified $($projectByPath.Count) solution projects."
