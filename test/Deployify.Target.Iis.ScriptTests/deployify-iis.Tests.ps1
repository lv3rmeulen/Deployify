#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }

# Runs deployify-iis.ps1 against IIS on this machine (no iis.host), the way IisRemote does.
# Needs an elevated Windows session with IIS and the ASP.NET Core Hosting Bundle, and the test
# app published for win-x64 in IIS_TEST_PACKAGE. The IIS workflow sets all of this up; see
# README.md in this folder to run them yourself.

BeforeAll {
    . (Join-Path $PSScriptRoot 'Helpers.ps1')
    if (-not $script:Package -or -not (Test-Path (Join-Path $script:Package 'TestApp.dll'))) {
        throw 'Set IIS_TEST_PACKAGE to the published TestApp (dotnet publish TestApp -r win-x64 -o <folder>).'
    }
    Clear-TestSites
}

AfterAll {
    Clear-TestSites
}

Describe 'Ping' {
    It 'reports IIS, its management API, the ASP.NET Core Module and an administrator' {
        $ping = Invoke-Iis 'Ping'
        $ping.management | Should -BeTrue
        $ping.aspNetCore | Should -BeTrue
        $ping.admin | Should -BeTrue
    }
}

Describe 'Apply' {
    BeforeAll {
        $script:site = New-TestSite 'web' 18101 @{ GREETING = 'hello' }
        $script:applied = Publish-TestSite $script:site @{ SECRET_VALUE = 's3cret' }
    }

    It 'creates the site, starts it and reports the change' {
        $script:applied.changed | Should -BeTrue
        (Wait-TestSite $script:site).state | Should -Be 'healthy'
        Get-TestPage 18101 | Should -Be 'hello'
    }

    It 'hands the app its secrets as environment variables' {
        Get-TestPage 18101 '/env/SECRET_VALUE' | Should -Be 's3cret'
    }

    It 'runs the app as its own application pool identity' {
        Get-TestPage 18101 '/whoami' | Should -Be 'IIS APPPOOL\test-web'
    }

    It 'lists the site with its release' {
        $listed = @((Invoke-Iis 'List').services) | Where-Object { $_.siteName -eq 'test-web' }
        $listed.release | Should -Be $script:site.release
        $listed.environment | Should -Be 'test'
        $listed.siteExists | Should -BeTrue
    }

    It 'leaves the site alone when nothing changed' {
        (Publish-TestSite $script:site @{ SECRET_VALUE = 's3cret' }).changed | Should -BeFalse
    }

    It 'keeps the secrets out of the release folder' {
        $release = Join-Path $script:SitesRoot "test-web\releases\$($script:site.release)"
        Get-ChildItem -Path $release -Recurse -File | Select-String -SimpleMatch 's3cret' | Should -BeNullOrEmpty
    }
}

Describe 'A new release and rollback' {
    BeforeAll {
        $script:first = New-TestSite 'roll' 18102 @{ GREETING = 'first' }
        Publish-TestSite $script:first | Out-Null
        Wait-TestSite $script:first | Out-Null
        $script:second = New-TestSite 'roll' 18102 @{ GREETING = 'second' } 'v2'
        Publish-TestSite $script:second | Out-Null
    }

    It 'switches the site to the new release' {
        (Wait-TestSite $script:second).state | Should -Be 'healthy'
        Get-TestPage 18102 | Should -Be 'second'
    }

    It 'reports the old release as not running any more' {
        $health = Invoke-Iis 'Health' @{ siteName = 'test-roll'; release = $script:first.release; healthPath = '/' }
        $health.state | Should -Be 'failed'
    }

    It 'goes back to the previous release with its own settings' {
        (Invoke-Iis 'Activate' @{ siteName = 'test-roll'; release = $script:first.release }).changed | Should -BeTrue
        (Wait-TestSite $script:first).state | Should -Be 'healthy'
        Get-TestPage 18102 | Should -Be 'first'
    }

    It 'keeps only keepReleases releases, and always the previous one' {
        foreach ($tag in 'v3', 'v4', 'v5') {
            $next = New-TestSite 'roll' 18102 @{ GREETING = $tag } $tag
            Publish-TestSite $next | Out-Null
            # As in a rollout: the next release goes out once this one is up and the old worker is gone.
            Wait-TestSite $next | Out-Null
            Start-Sleep -Seconds 3
        }
        $releases = @(Get-ChildItem -Path (Join-Path $script:SitesRoot 'test-roll\releases') -Directory | ForEach-Object Name)
        $why = ''
        if ($releases.Count -gt 3) {
            # Why the extra ones stayed: try removing them here.
            foreach ($extra in $releases | Where-Object { $_ -notlike 'v5-*' -and $_ -notlike 'v4-*' -and $_ -notlike 'v3-*' }) {
                try { Remove-Item -Path (Join-Path $script:SitesRoot "test-roll\releases\$extra") -Recurse -Force -ErrorAction Stop; $why += " $extra removed on a second try;" }
                catch { $why += " $extra`: $($_.Exception.Message);" }
            }
        }
        $releases.Count | Should -Be 3 -Because "these are left: $($releases -join ', ').$why"
        $releases | Where-Object { $_ -like 'v5-*' } | Should -Not -BeNullOrEmpty
        $releases | Where-Object { $_ -like 'v4-*' } | Should -Not -BeNullOrEmpty
    }
}

Describe 'A release that fails to start' {
    BeforeAll {
        $script:broken = New-TestSite 'broken' 18103 @{ CRASH = '1' }
        Publish-TestSite $script:broken | Out-Null
    }

    It 'fails the health check' {
        (Wait-TestSite $script:broken).state | Should -Be 'failed'
    }

    It 'shows the ASP.NET Core Module''s event log entries in its logs' {
        $logs = Invoke-Iis 'Logs' @{ siteName = 'test-broken'; tail = 200; follow = $false }
        @($logs.lines) | Where-Object { $_.instance -eq 'event-log' } | Should -Not -BeNullOrEmpty
    }
}

Describe 'A new site that fails to start' {
    BeforeAll {
        $script:holder = Start-PortHolder 18106
        $script:blocked = New-TestSite 'blocked' 18106
    }

    AfterAll {
        if ($script:holder) { Stop-Process -Id $script:holder.Id -Force -ErrorAction SilentlyContinue }
    }

    It 'fails the apply' {
        { Publish-TestSite $script:blocked } | Should -Throw '*could not start*'
    }

    It 'is still listed as a Deployify site, with no release' {
        $listed = @((Invoke-Iis 'List').services) | Where-Object { $_.siteName -eq 'test-blocked' }
        $listed | Should -Not -BeNullOrEmpty
        $listed.release | Should -BeNullOrEmpty
    }

    It 'is deployed by the next apply once its port is free' {
        Stop-Process -Id $script:holder.Id -Force
        $script:holder.WaitForExit(10000) | Out-Null
        (Publish-TestSite $script:blocked).changed | Should -BeTrue
        (Wait-TestSite $script:blocked).state | Should -Be 'healthy'
    }

    It 'can be deleted' {
        @((Invoke-Iis 'Delete' @{ siteName = 'test-blocked' }).removed) | Should -Contain 'site test-blocked'
        Test-IisSite 'test-blocked' | Should -BeFalse
    }
}

Describe 'Binding clashes' {
    It 'refuses a port another site has, before changing anything' {
        New-ManualSite 'manual-clash' 18107
        { Publish-TestSite (New-TestSite 'clash' 18107) } | Should -Throw "*taken by site 'manual-clash'*"
        Test-IisSite 'test-clash' | Should -BeFalse
        @((Invoke-Iis 'List').services) | Where-Object { $_.siteName -eq 'test-clash' } | Should -BeNullOrEmpty
    }

    It 'refuses a second environment on the same ports' {
        Publish-TestSite (New-TestSite 'shared' 18108) | Out-Null
        { Publish-TestSite (New-TestSite 'shared' 18108 -Environment 'other') } | Should -Throw '*iis.basePort*'
        Test-IisSite 'other-shared' | Should -BeFalse
    }

    It 'lets another site have the same port for another host name' {
        $site = New-TestSite 'named' 18109
        $site.bindings = @(@{ protocol = 'http'; port = 18109; hostName = 'named.example.test' })
        Publish-TestSite $site | Out-Null
        $other = New-TestSite 'named' 18109 -Environment 'other'
        $other.bindings = @(@{ protocol = 'http'; port = 18109; hostName = 'other.example.test' })
        (Publish-TestSite $other).changed | Should -BeTrue
    }
}

Describe 'Delete' {
    It 'removes the site, its application pool and its folder' {
        $site = New-TestSite 'gone' 18104
        Publish-TestSite $site | Out-Null
        $removed = @((Invoke-Iis 'Delete' @{ siteName = 'test-gone' }).removed)
        $removed | Should -Contain 'site test-gone'
        $removed | Should -Contain 'application pool test-gone'
        Test-Path (Join-Path $script:SitesRoot 'test-gone') | Should -BeFalse
        Test-IisSite 'test-gone' | Should -BeFalse
    }

    It 'refuses a site Deployify did not deploy' {
        New-ManualSite 'manual-site' 18105
        { Invoke-Iis 'Delete' @{ siteName = 'manual-site' } } | Should -Throw '*not deployed by Deployify*'
        Test-IisSite 'manual-site' | Should -BeTrue
    }
}
