# Builds DesktopGif.exe with the C# compiler that ships with Windows. Nothing to install.
param([string]$Out = "$(Split-Path $PSScriptRoot)\DesktopGif.exe")   # the app lives one folder up
$ErrorActionPreference = 'Stop'
$here = $PSScriptRoot

# The icon is app.ico; run make-icon.ps1 to regenerate it from an image.

& "$env:WINDIR\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /target:winexe /platform:anycpu /optimize+ /warn:4 /codepage:65001 `
    "/win32icon:$here\app.ico" "/win32manifest:$here\app.manifest" "/out:$Out" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll "$here\DesktopGif.cs"
if ($LASTEXITCODE -ne 0) { throw 'Build failed' }
Get-Item $Out | Select-Object FullName, Length

# Explorer remembers icons by file path, so tell it to reload in case the icon changed
Add-Type -Namespace Win -Name Shell -MemberDefinition @'
[DllImport("shell32.dll", CharSet = CharSet.Unicode)] public static extern void SHChangeNotify(int ev, uint flags, string path, IntPtr unused);
'@
[Win.Shell]::SHChangeNotify(0x2000, 0x1005, $Out, [IntPtr]::Zero)       # this file changed
[Win.Shell]::SHChangeNotify(0x8000000, 0x1000, $null, [IntPtr]::Zero)   # reload icons
