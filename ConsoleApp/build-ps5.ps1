param(
    [Parameter(Mandatory = $true)]
    [string]$Unity,

    [string]$Output = (Join-Path $PSScriptRoot "Builds\PS5")
)

$ErrorActionPreference = "Stop"
if (-not (Test-Path $Unity -PathType Leaf)) {
    throw "Unity executable was not found: $Unity"
}

$outputPath = [System.IO.Path]::GetFullPath($Output)
$logPath = Join-Path $outputPath "unity-build.log"
New-Item -ItemType Directory -Path $outputPath -Force | Out-Null

& $Unity -batchmode -quit -projectPath $PSScriptRoot -buildTarget PS5 `
    -executeMethod Ps5Vm.Editor.ConsoleBuild.BuildPlayStation5 `
    -ps5vmOutput $outputPath -logFile $logPath

if ($LASTEXITCODE -ne 0) {
    throw "Unity exited with code $LASTEXITCODE. See $logPath."
}
Write-Output "Unity build output: $outputPath"
