BeforeAll {
    . (Join-Path $PSScriptRoot '../../scripts/github/GitHub.ps1')
}

Describe 'GitHub delivery discovers existing pull requests' {
    BeforeEach {
        Set-StrictMode -Version Latest
        $script:Context = [pscustomobject]@{ repository = 'example/product'; headers = @{} }
        $script:Pulls = @()
        $script:Ref = $null
        Mock Invoke-RestMethod {
            if ($Uri -match '/pulls\?') {
                # Invoke-RestMethod emits a JSON array as one pipeline object,
                # including an empty array. Do not flatten it in this mock.
                Write-Output -NoEnumerate $script:Pulls
            }
            else { $script:Ref }
        }
    }

    It 'allows first delivery when GitHub returns an empty array' {
        $result = Get-FoundryGitHubDeliveryState -Context $script:Context -Branch 'feature/bootstrap' -Base main
        $result.branchExists | Should -BeFalse
        $result.tip | Should -BeExactly ''
        $result.pullRequestId | Should -BeExactly ''
        $result.pullRequestStatus | Should -BeExactly ''
        Should -Invoke Invoke-RestMethod -Times 2 -Exactly
    }

    It 'retains an existing branch even when there is no pull request' {
        $script:Ref = [pscustomobject]@{ object = [pscustomobject]@{ sha = ('a' * 40) } }
        $result = Get-FoundryGitHubDeliveryState -Context $script:Context -Branch 'feature/bootstrap' -Base main
        $result.branchExists | Should -BeTrue
        $result.tip | Should -BeExactly ('a' * 40)
        $result.pullRequestId | Should -BeExactly ''
    }

    It 'reuses a single existing PR instead of creating a duplicate' {
        $script:Pulls = @([pscustomobject]@{
            number = 12; state = 'open'
            head = [pscustomobject]@{ ref = 'feature/bootstrap' }
            base = [pscustomobject]@{ ref = 'main' }
        })
        $result = Get-FoundryGitHubDeliveryState -Context $script:Context -Branch 'feature/bootstrap' -Base main
        $result.pullRequestId | Should -BeExactly '12'
        $result.pullRequestStatus | Should -BeExactly 'open'
    }

    It 'selects the newest matching PR and excludes other head or base refs' {
        $script:Pulls = @(
            [pscustomobject]@{ number = 10; state = 'open'; head = @{ ref = 'feature/bootstrap' }; base = @{ ref = 'main' } }
            [pscustomobject]@{ number = 2; state = 'closed'; head = @{ ref = 'feature/bootstrap' }; base = @{ ref = 'main' } }
            [pscustomobject]@{ number = 21; state = 'open'; head = @{ ref = 'feature/other' }; base = @{ ref = 'main' } }
            [pscustomobject]@{ number = 22; state = 'open'; head = @{ ref = 'feature/bootstrap' }; base = @{ ref = 'release' } }
            [pscustomobject]@{ number = 23; state = 'open'; head = @{ ref = 'Feature/bootstrap' }; base = @{ ref = 'main' } }
        )
        $result = Get-FoundryGitHubDeliveryState -Context $script:Context -Branch 'feature/bootstrap' -Base main
        $result.pullRequestId | Should -BeExactly '10'
        $result.pullRequestStatus | Should -BeExactly 'open'
    }

    It 'does not treat a failed GitHub request as an empty list' {
        Mock Invoke-RestMethod { throw 'transport unavailable' } -ParameterFilter { $Uri -match '/pulls\?' }
        { Get-FoundryGitHubDeliveryState -Context $script:Context -Branch 'feature/bootstrap' -Base main } |
            Should -Throw '*GitHub GET pulls*failed*'
    }

    It 'rejects an unexpected response instead of reporting no existing PR' {
        $script:Pulls = @([pscustomobject]@{ message = 'unexpected response' })
        { Get-FoundryGitHubDeliveryState -Context $script:Context -Branch 'feature/bootstrap' -Base main } |
            Should -Throw
    }
}
