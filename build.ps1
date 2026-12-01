# Builds bin\SonosTray.exe with the C# compiler that ships with Windows (.NET Framework 4.x).
# No SDK or Visual Studio needed.
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$csc = Join-Path $env:WINDIR 'Microsoft.NET\Framework64\v4.0.30319\csc.exe'
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc (.NET Framework 4.x is part of Windows 10/11)." }

New-Item -ItemType Directory -Force (Join-Path $root 'bin') | Out-Null
& $csc /nologo /nowarn:649 /target:winexe /optimize+ `
    "/out:$root\bin\SonosTray.exe" "/win32icon:$root\SonosTray.ico" `
    /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:System.Xml.dll /r:System.Core.dll `
    "$root\src\SonosTray.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed.' }

Write-Host "Built bin\SonosTray.exe"
Write-Host "Install (copies to %LOCALAPPDATA%\SonosTray, starts with Windows, adds a Start menu shortcut):"
Write-Host "  & `"$root\bin\SonosTray.exe`" --install"
