# Builds app\IcpBridge.exe with the C# compiler that ships with Windows.
# The export script is embedded in the exe; the app installs it into Saved Games itself.
$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $MyInvocation.MyCommand.Path
$csc = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319\csc.exe'
New-Item -ItemType Directory -Force (Join-Path $root 'app') | Out-Null
& $csc /nologo /target:winexe /optimize+ /platform:x64 `
    "/out:$(Join-Path $root 'app\IcpBridge.exe')" `
    /r:System.dll /r:System.Core.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
    "/resource:$(Join-Path $root 'lua\IcpBridgeExport.lua'),IcpBridgeExport.lua" `
    "/resource:$(Join-Path $root 'lua\ControlList.lua'),ControlList.lua" `
    "/win32icon:$(Join-Path $root 'src\app.ico')" `
    (Join-Path $root 'src\IcpBridge.cs') (Join-Path $root 'src\Setup.cs') (Join-Path $root 'src\Ui.cs')
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
"Built app\IcpBridge.exe"
