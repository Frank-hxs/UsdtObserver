[CmdletBinding()]
param(
    [string]$ProgramDir = (Get-Location).Path,
    [string]$Source,
    [switch]$Apply
)

$ErrorActionPreference = 'Stop'
$application = (Resolve-Path -LiteralPath $ProgramDir).ProviderPath
if ([string]::IsNullOrWhiteSpace($Source)) {
    $Source = $application
}
$sourcePath = (Resolve-Path -LiteralPath $Source).ProviderPath
$runner = Join-Path $PSScriptRoot 'migration-tool\Observer.MySqlAdmin.exe'
if (-not (Test-Path -LiteralPath $runner -PathType Leaf)) {
    throw '找不到 migration-tool\Observer.MySqlAdmin.exe。请将迁移压缩包完整解压后运行脚本。'
}
$mode = if ($Apply) { 'apply' } else { 'plan' }
$originalEncoding = [Console]::OutputEncoding
try {
    [Console]::OutputEncoding = [System.Text.UTF8Encoding]::new($false)
    & $runner 'import-local' $application $sourcePath $mode
    $migrationExitCode = $LASTEXITCODE
}
finally {
    [Console]::OutputEncoding = $originalEncoding
}
exit $migrationExitCode
