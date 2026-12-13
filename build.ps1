$ErrorActionPreference = "Stop"

$csc = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
$wpf = "C:\Windows\Microsoft.NET\Framework64\v4.0.30319\WPF"

if (-not (Test-Path $csc)) {
    throw "csc.exe not found at $csc (.NET Framework 4.x is required)."
}

New-Item -ItemType Directory -Force -Path "$PSScriptRoot\dist" | Out-Null

& $csc /nologo /target:winexe /optimize+ `
    /out:"$PSScriptRoot\dist\EnOnPassword.exe" `
    /r:System.Windows.Forms.dll `
    /r:System.Drawing.dll `
    /r:"$wpf\UIAutomationClient.dll" `
    /r:"$wpf\UIAutomationTypes.dll" `
    "$PSScriptRoot\Program.cs"

if ($LASTEXITCODE -ne 0) {
    exit $LASTEXITCODE
}

Write-Host "Built: $PSScriptRoot\dist\EnOnPassword.exe"
