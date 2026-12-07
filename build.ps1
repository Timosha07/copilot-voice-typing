$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc"
}

$src = Join-Path $PSScriptRoot "CopilotToVoice.cs"
$out = Join-Path $PSScriptRoot "CopilotToVoice.exe"

& $csc `
    /nologo `
    /codepage:65001 `
    /utf8output `
    /target:winexe `
    /platform:x64 `
    /optimize+ `
    /out:$out `
    /reference:System.dll `
    /reference:System.Drawing.dll `
    /reference:System.Windows.Forms.dll `
    $src

if ($LASTEXITCODE -ne 0) {
    throw "Compilation failed with exit code $LASTEXITCODE"
}

Write-Host "Built successfully: $out"
