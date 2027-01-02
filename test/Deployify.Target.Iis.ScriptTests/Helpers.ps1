# Shared by the IIS script tests: runs deployify-iis.ps1 the way IisRemote does (request on
# standard input, one '##deployify {json}' line back), against IIS on this machine.

$script:IisScript = (Resolve-Path (Join-Path $PSScriptRoot '..\..\src\Deployify.Target.Iis\Scripts\deployify-iis.ps1')).Path
$script:Shell = if ($env:IIS_TEST_SHELL) { $env:IIS_TEST_SHELL } else { 'pwsh' }
$script:Package = $env:IIS_TEST_PACKAGE
$script:SitesRoot = if ($env:IIS_TEST_ROOT) { $env:IIS_TEST_ROOT } else { 'C:\inetpub\deployify-tests' }
$script:Environment = 'test'

# Runs one action and returns its result, or throws with the script's error output.
function Invoke-Iis([string]$Action, [hashtable]$Request = @{}) {
    $Request.sitesRoot = $script:SitesRoot
    $Request.connection = @{ host = $null; transport = 'WinRm' }
    $json = ConvertTo-Json -InputObject $Request -Depth 20 -Compress
    $output = $json | & $script:Shell -NoLogo -NoProfile -NonInteractive -ExecutionPolicy Bypass -File $script:IisScript -Action $Action 2>&1
    $code = $LASTEXITCODE
    $text = @($output | ForEach-Object { "$_" })
    if ($code -ne 0) { throw "IIS $Action failed: $($text -join "`n")" }
    $line = $text | Where-Object { $_.StartsWith('##deployify ') } | Select-Object -Last 1
    if (-not $line) { throw "IIS $Action returned no result: $($text -join "`n")" }
    return ($line.Substring(12) | ConvertFrom-Json)
}

# A site as IisDeploymentTarget sends it. The fingerprint is random: the script only stores it.
function New-TestSite([string]$Service, [int]$Port, [hashtable]$Env = @{}, [string]$Tag = 'v1', [string]$Environment = $script:Environment) {
    $fingerprint = ([guid]::NewGuid().ToString('N') + [guid]::NewGuid().ToString('N'))
    return @{
        service               = $Service
        siteName              = "$Environment-$Service"
        environment           = $Environment
        imageTag              = $Tag
        bindings              = @(@{ protocol = 'http'; port = $Port; hostName = '' })
        env                   = $Env
        secretKeys            = @()
        dependsOn             = @()
        appPoolIdentity       = 'ApplicationPoolIdentity'
        alwaysRunning         = $true
        certificateThumbprint = $null
        certificateStore      = 'My'
        keepReleases          = 3
        fingerprint           = $fingerprint
        release               = "$Tag-$($fingerprint.Substring(0, 12))"
    }
}

function Publish-TestSite($Site, [hashtable]$Secrets = @{}) {
    return Invoke-Iis 'Apply' @{ site = $Site; secrets = $Secrets; packagePath = $script:Package }
}

# Asks Health until it stops saying 'progressing'.
function Wait-TestSite($Site, [int]$Seconds = 90) {
    $deadline = (Get-Date).AddSeconds($Seconds)
    do {
        $health = Invoke-Iis 'Health' @{ siteName = $Site.siteName; release = $Site.release; healthPath = '/' }
        if ($health.state -ne 'progressing') { return $health }
        Start-Sleep -Seconds 2
    } while ((Get-Date) -lt $deadline)
    return $health
}

function Get-TestPage([int]$Port, [string]$Path = '/') {
    return (Invoke-WebRequest -UseBasicParsing -Uri "http://localhost:$Port$Path" -TimeoutSec 30).Content
}

# Removes every site the tests deployed, whatever state an earlier run left it in.
function Clear-TestSites {
    if (Test-Path $script:SitesRoot) {
        foreach ($dir in Get-ChildItem -Path $script:SitesRoot -Directory) {
            try { Invoke-Iis 'Delete' @{ siteName = $dir.Name; environment = $null } | Out-Null } catch { }
        }
    }
    foreach ($name in Get-IisNames 'site') { if ($name -match '^(test|other|manual)-') { & $script:AppCmd delete site $name | Out-Null } }
    foreach ($name in Get-IisNames 'apppool') { if ($name -match '^(test|other|manual)-') { & $script:AppCmd delete apppool $name | Out-Null } }
    if (Test-Path $script:SitesRoot) { Remove-Item -Path $script:SitesRoot -Recurse -Force -ErrorAction SilentlyContinue }
}

$script:AppCmd = Join-Path $env:windir 'system32\inetsrv\appcmd.exe'

# The names of IIS's sites or application pools ('site' or 'apppool').
function Get-IisNames([string]$Kind) {
    return @(& $script:AppCmd list $Kind /text:name)
}

function Test-IisSite([string]$Name) {
    return (Get-IisNames 'site') -contains $Name
}

# A site made by hand, which Deployify must leave alone.
function New-ManualSite([string]$Name, [int]$Port) {
    $path = Join-Path 'C:\inetpub' $Name
    New-Item -ItemType Directory -Force -Path $path | Out-Null
    & $script:AppCmd add site /name:$Name /bindings:"http/*:${Port}:" /physicalPath:$path | Out-Null
}

# Another program listening on $Port, as when something outside IIS already uses it. Stop it
# with Stop-Process.
function Start-PortHolder([int]$Port) {
    $command = "`$l = [System.Net.Sockets.TcpListener]::new([System.Net.IPAddress]::Any, $Port); `$l.Start(); Start-Sleep -Seconds 900"
    $process = Start-Process -FilePath 'pwsh' -ArgumentList '-NoProfile', '-Command', $command -WindowStyle Hidden -PassThru
    $deadline = (Get-Date).AddSeconds(30)
    while (-not (Get-NetTCPConnection -LocalPort $Port -State Listen -ErrorAction SilentlyContinue)) {
        if ((Get-Date) -gt $deadline) { throw "Nothing started listening on port $Port." }
        Start-Sleep -Milliseconds 250
    }
    return $process
}

# The status code of asking the app on $Port to read $File, which it gets 403 for when the
# file is closed to it.
function Get-ReadStatus([int]$Port, [string]$File) {
    $uri = "http://localhost:$Port/read?path=$([uri]::EscapeDataString($File))"
    return (Invoke-WebRequest -UseBasicParsing -Uri $uri -TimeoutSec 30 -SkipHttpErrorCheck).StatusCode
}

# Each test file starts with this: the tests deploy the published test app.
function Assert-TestPackage {
    if (-not $script:Package -or -not (Test-Path (Join-Path $script:Package 'TestApp.dll'))) {
        throw 'Set IIS_TEST_PACKAGE to the published TestApp (dotnet publish TestApp -r win-x64 -o <folder>).'
    }
}
