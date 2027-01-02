# IIS script tests

Pester tests for `src/Deployify.Target.Iis/Scripts/deployify-iis.ps1`, the script that does the IIS
work for the IIS target. They run each action against IIS on the machine they run on, as
`IisRemote` does with no `iis.host`: the request goes in on standard input and the
`##deployify {json}` line comes back.

The [IIS workflow](../../.github/workflows/iis.yml) runs them on a Windows runner, once with
PowerShell 7 and once with Windows PowerShell 5.1.

To run them yourself you need an elevated PowerShell 7 session on a Windows machine with IIS
(`Web-Server`, `Web-Scripting-Tools`, `Web-AppInit`), the ASP.NET Core Hosting Bundle and Pester 5.
Each `*.Tests.ps1` file covers one part of the script; they all dot-source `Helpers.ps1` and
start with `Assert-TestPackage`. They create and remove sites named `test-*` and `other-*`, with ports from 18100 up, under
`C:\inetpub\deployify-tests`, so use a machine whose IIS you don't mind them changing.

```powershell
dotnet publish test/Deployify.Target.Iis.ScriptTests/TestApp -c Release -r win-x64 -o $env:TEMP\testapp
$env:IIS_TEST_PACKAGE = "$env:TEMP\testapp"
$env:IIS_TEST_SHELL = 'pwsh'   # or 'powershell' for Windows PowerShell 5.1
Invoke-Pester test/Deployify.Target.Iis.ScriptTests
```
