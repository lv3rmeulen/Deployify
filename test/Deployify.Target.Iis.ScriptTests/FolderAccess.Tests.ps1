#Requires -Modules @{ ModuleName = 'Pester'; ModuleVersion = '5.0' }

# See deployify-iis.Tests.ps1 for what these tests need.

BeforeAll {
    . (Join-Path $PSScriptRoot 'Helpers.ps1')
    Assert-TestPackage
}

AfterAll {
    Clear-TestSites
}

Describe 'Folder access' {
    BeforeAll {
        $script:a = New-TestSite 'iso-a' 18110
        $script:b = New-TestSite 'iso-b' 18111 @{}
        $script:b.captureStdout = $true
        Publish-TestSite $script:a | Out-Null
        Publish-TestSite $script:b | Out-Null
        Wait-TestSite $script:a | Out-Null
        Wait-TestSite $script:b | Out-Null
        $script:aConfig = Join-Path $script:SitesRoot "test-iso-a\releases\$($script:a.release)\web.config"
        $script:bConfig = Join-Path $script:SitesRoot "test-iso-b\releases\$($script:b.release)\web.config"
    }

    It 'lets an app read its own release' {
        Get-ReadStatus 18110 $script:aConfig | Should -Be 200
    }

    It 'keeps other apps out of a site''s release' {
        Get-ReadStatus 18110 $script:bConfig | Should -Be 403
    }

    It 'keeps other apps out of a site''s logs' {
        Get-TestPage 18111 | Out-Null
        $log = Get-ChildItem -Path (Join-Path $script:SitesRoot 'test-iso-b\logs') -Filter 'stdout*.log' | Select-Object -First 1
        $log | Should -Not -BeNullOrEmpty
        Get-ReadStatus 18110 $log.FullName | Should -Be 403
    }

    It 'gives the releases folder to Administrators, SYSTEM and the site''s pool only' {
        $acl = Get-Acl -Path (Join-Path $script:SitesRoot 'test-iso-a\releases')
        $acl.AreAccessRulesProtected | Should -BeTrue
        $who = @($acl.Access | ForEach-Object { $_.IdentityReference.Value })
        $who | Should -Contain 'IIS APPPOOL\test-iso-a'
        $who | Where-Object { $_ -match 'Users|IIS_IUSRS|Everyone' } | Should -BeNullOrEmpty
    }
}
