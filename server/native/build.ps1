# Rebuilds screen-guard.exe with the C# compiler bundled with Windows/.NET Framework.
# No SDK or extra download is required.
$ErrorActionPreference = 'Stop'
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path -LiteralPath $csc)) {
  $csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework\v4.0.30319\csc.exe'
}
if (-not (Test-Path -LiteralPath $csc)) {
  throw 'csc.exe was not found. Install .NET Framework 4.x or build on Windows 10/11.'
}
$source = Join-Path $PSScriptRoot 'ScreenGuard.cs'
$output = Join-Path $PSScriptRoot 'screen-guard.exe'
& $csc /nologo /target:winexe /optimize+ /platform:anycpu /codepage:65001 ('/out:' + $output) $source
if ($LASTEXITCODE -ne 0) { throw ('csc failed with exit code ' + $LASTEXITCODE) }
Write-Host ('[screen-guard] built ' + $output)
