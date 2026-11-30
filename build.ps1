# Builds dist\PCCare.exe and dist\PCCare-Setup.exe with the C# compiler that ships with Windows
# (.NET Framework 4.x - no SDK or downloads needed), then dist\PC-Care.zip for release.
# Works the same on a Windows PC and on GitHub Actions (windows-latest).
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$src = Join-Path $root 'src'; $dist = Join-Path $root 'dist'
New-Item -ItemType Directory -Force $dist | Out-Null
$csc = "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe"
if (-not (Test-Path $csc)) { throw "C# compiler not found at $csc" }

$refs = '/r:System.dll', '/r:System.Core.dll', '/r:System.Drawing.dll', '/r:System.Windows.Forms.dll', '/r:System.Xml.dll', '/r:Microsoft.CSharp.dll', '/r:System.Management.dll', '/r:System.ServiceProcess.dll'
$common = '/nologo', '/target:winexe', '/optimize+', '/platform:anycpu', "/win32icon:$(Join-Path $src 'pccare.ico')", "/win32manifest:$(Join-Path $src 'app.manifest')"

& $csc @common @refs "/out:$(Join-Path $dist 'PCCare.exe')" (Join-Path $src 'PCCare.cs') (Join-Path $src 'Common.cs')
if ($LASTEXITCODE) { throw 'PCCare.exe failed to compile' }
& $csc @common @refs "/out:$(Join-Path $dist 'PCCare-Setup.exe')" (Join-Path $src 'Setup.cs') (Join-Path $src 'Common.cs')
if ($LASTEXITCODE) { throw 'PCCare-Setup.exe failed to compile' }

# Release zip: Setup installs the PCCare.exe that sits next to it (both are signed in CI).
$readme = Join-Path $dist 'How to install.txt'
@"
PC Care - keep your Windows computer fast

1. Right-click PC-Care.zip and choose "Extract All", then "Extract".
2. Open the extracted folder and double-click PCCare-Setup.exe.
3. Open PC Care from the Start menu or the Desktop icon.

To remove it: Settings > Apps > Installed apps > PC Care > Uninstall.
Source code and privacy policy: https://github.com/sajimathai/pc-care
"@ | Set-Content $readme -Encoding UTF8
$zip = Join-Path $dist 'PC-Care.zip'
if (Test-Path $zip) { Remove-Item $zip -Force }
Compress-Archive -Path (Join-Path $dist 'PCCare.exe'), (Join-Path $dist 'PCCare-Setup.exe'), $readme -DestinationPath $zip
Get-ChildItem $dist | Select-Object Name, @{ n = 'KB'; e = { [int]($_.Length / 1KB) } }
