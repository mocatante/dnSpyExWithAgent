# Build dnSpyExWithAgent (.NET Framework 4.8) and deploy the Python agent files
# next to the built dnSpy.exe.
#
# Usage (from a fork clone, or from the local root that contains src\):
#   .\build-agent.ps1
#   .\build-agent.ps1 -DotNet "D:\path\to\dotnet.exe"
param(
    [string]$DotNet = ''
)
$ErrorActionPreference = 'Stop'

$root = $PSScriptRoot
if (Test-Path (Join-Path $root 'dnSpy\dnSpy\dnSpy.csproj')) {
    $src = $root                      # fork clone: source tree is the repo root
}
elseif (Test-Path (Join-Path $root 'src\dnSpy\dnSpy\dnSpy.csproj')) {
    $src = Join-Path $root 'src'      # local layout: <root>\src + <root>\agent
}
else {
    throw "Cannot find dnSpy\dnSpy\dnSpy.csproj under $root"
}

if (-not $DotNet) {
    $candidates = @(
        (Join-Path $root 'dotnet11\dotnet.exe'),
        (Join-Path (Split-Path -Parent $root) 'dotnet11\dotnet.exe')
    )
    $found = $candidates | Where-Object { Test-Path $_ } | Select-Object -First 1
    if ($found) { $DotNet = $found } else { $DotNet = 'dotnet' }
}

Push-Location $src
try {
    & $DotNet build -v:m -c Release -p:TargetFrameworks=net48 -p:TargetFramework=net48
    if ($LASTEXITCODE) { throw "Build failed ($LASTEXITCODE)" }
}
finally {
    Pop-Location
}

$outDir = Join-Path $src 'dnSpy\dnSpy\bin\Release\net48'
if (-not (Test-Path (Join-Path $outDir 'dnSpy.exe'))) {
    throw "Build output not found: $outDir"
}

$agentSrc = Join-Path $root 'agent'
$agentDst = Join-Path $outDir 'agent'
if (-not (Test-Path (Join-Path $agentSrc 'agent.py'))) {
    throw "Missing source agent folder: $agentSrc"
}
New-Item -ItemType Directory -Force -Path $agentDst | Out-Null

foreach ($name in 'agent.py', 'tools.py') {
    Copy-Item (Join-Path $agentSrc $name) (Join-Path $agentDst $name) -Force
}

$envDst = Join-Path $agentDst '.env'
if (-not (Test-Path $envDst)) {
    Copy-Item (Join-Path $agentSrc '.env.example') $envDst
    Write-Host "Created $envDst -- fill in DEEPSEEK_API_KEY."
}

$runtimeSrc = Join-Path $agentSrc 'runtime'
$runtimeDst = Join-Path $agentDst 'runtime'
if ((Test-Path $runtimeSrc) -and -not (Test-Path $runtimeDst)) {
    Copy-Item $runtimeSrc $runtimeDst -Recurse -Force
    Write-Host "Copied Python runtime from $runtimeSrc"
}

Write-Host "`nBuilt: $(Join-Path $outDir 'dnSpy.exe')"
Write-Host "Agent: $agentDst"
