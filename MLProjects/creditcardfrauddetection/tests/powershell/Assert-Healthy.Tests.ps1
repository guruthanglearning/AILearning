# Pester 5 tests for scripts/powershell/Assert-Healthy.ps1. Run under both Windows
# PowerShell 5.1 and PowerShell 7:
#   Invoke-Pester tests/powershell                 (from the project root)
# Needs Python 3 for the stub server: $env:HEALTH_TEST_PYTHON, else the shared venv's
# python.exe, else "python" on PATH.

BeforeAll {
    $script:ProjectRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
    . (Join-Path $ProjectRoot "scripts\powershell\Assert-Healthy.ps1")

    $shared = "D:\Study\AILearning\shared_Environment\Scripts\python.exe"
    $python = if ($env:HEALTH_TEST_PYTHON) { $env:HEALTH_TEST_PYTHON } elseif (Test-Path $shared) { $shared } else { "python" }

    $script:StubOut = [IO.Path]::GetTempFileName()
    $script:StubErr = [IO.Path]::GetTempFileName()
    $script:Stub = Start-Process -FilePath $python -ArgumentList @("-u", (Join-Path $PSScriptRoot "health_stub_server.py")) `
        -RedirectStandardOutput $StubOut -RedirectStandardError $StubErr -NoNewWindow -PassThru
    $port = $null
    for ($i = 0; $i -lt 100 -and -not $port; $i++) {
        Start-Sleep -Milliseconds 100
        $first = Get-Content $StubOut -TotalCount 1 -ErrorAction SilentlyContinue
        if ($first -match '^\d+$') { $port = [int]$first }
        if ($Stub.HasExited) { break }
    }
    if (-not $port) { throw "Stub server didn't start: $(Get-Content -Raw $StubErr)" }
    $script:Base = "http://127.0.0.1:$port"

    # A port with nothing listening: bind a free one, then release it
    $listener = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $listener.Start()
    $script:ClosedPort = $listener.LocalEndpoint.Port
    $listener.Stop()

    # One attempt, no delay: each test is a single request
    function script:Invoke-Check([hashtable]$Check) {
        Assert-Healthy -Checks @($Check) -Attempts 1 -DelaySeconds 0 6>$null
    }
}

AfterAll {
    if ($Stub -and -not $Stub.HasExited) { Stop-Process -Id $Stub.Id -Force }
    Remove-Item $StubOut, $StubErr -ErrorAction SilentlyContinue
}

Describe "Test-JsonStatus" {
    It "accepts a JSON object whose top-level status equals the value" {
        Test-JsonStatus -Body '{"status": "healthy", "version": "1.0"}' -Expected "healthy" | Should -BeTrue
    }
    It "accepts leading whitespace before the object" {
        Test-JsonStatus -Body "  `n{`"status`": `"healthy`"}" -Expected "healthy" | Should -BeTrue
    }
    It "rejects <Case>" -ForEach @(
        @{ Case = "a different status";             Body = '{"status": "degraded"}' }
        @{ Case = "a key in a different case";      Body = '{"Status": "healthy"}' }
        @{ Case = "a value in a different case";    Body = '{"status": "Healthy"}' }
        @{ Case = "a non-string status (array)";    Body = '{"status": ["healthy"]}' }
        @{ Case = "a non-string status (object)";   Body = '{"status": {"value": "healthy"}}' }
        @{ Case = "a non-string status (boolean)";  Body = '{"status": true}' }
        @{ Case = "a root array";                   Body = '[{"status": "healthy"}]' }
        @{ Case = "a nested status only";           Body = '{"detail": {"status": "healthy"}}' }
        @{ Case = "invalid JSON";                   Body = '{"status": "healthy"' }
        @{ Case = "an empty object";                Body = '{}' }
        @{ Case = "an empty body";                  Body = '' }
        @{ Case = "plain text";                     Body = 'healthy' }
    ) {
        Test-JsonStatus -Body $Body -Expected "healthy" | Should -BeFalse
    }
}

Describe "Assert-Healthy over HTTP" {
    Context "passes" {
        It "<Case>" -ForEach @(
            @{ Case = "Exact: trimmed body matches";                    Path = "/exact-ok";     Rule = @{ Exact = "ok" } }
            @{ Case = "Exact: octet-stream (byte[] body) is decoded";   Path = "/exact-octet";  Rule = @{ Exact = "ok" } }
            @{ Case = "JsonStatus: matching top-level status";          Path = "/json-healthy"; Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: octet-stream (byte[] body) decoded"; Path = "/json-octet";   Rule = @{ JsonStatus = "healthy" } }
        ) {
            $check = @{ Name = "stub"; Url = "$Base$Path" } + $Rule
            { Invoke-Check $check } | Should -Not -Throw
        }

        It "sends the HostHeader as the Host header" {
            { Invoke-Check @{ Name = "stub"; Url = "$Base/host-check"; HostHeader = "api.example.test"; JsonStatus = "healthy" } } |
                Should -Not -Throw
        }
    }

    Context "fails" {
        It "<Case>" -ForEach @(
            @{ Case = "Exact: case differs";                     Path = "/exact-upper";       Rule = @{ Exact = "ok" } }
            @{ Case = "Exact: JSON body isn't the text";         Path = "/json-healthy";      Rule = @{ Exact = "ok" } }
            @{ Case = "JsonStatus: different status";            Path = "/json-unhealthy";    Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: key case differs";            Path = "/json-key-case";     Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: value case differs";          Path = "/json-value-case";   Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: non-string status";           Path = "/json-non-string";   Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: root array";                  Path = "/json-root-array";   Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: nested status only";          Path = "/json-nested";       Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: invalid JSON";                Path = "/json-invalid";      Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: empty object";                Path = "/json-empty-object"; Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "JsonStatus: text body";                   Path = "/exact-ok";          Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "HTTP 500 with a matching body";           Path = "/server-error";      Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "redirect isn't followed";                 Path = "/redirect";          Rule = @{ JsonStatus = "healthy" } }
            @{ Case = "HTTP 404";                                Path = "/missing";           Rule = @{ Exact = "ok" } }
        ) {
            $check = @{ Name = "stub"; Url = "$Base$Path" } + $Rule
            { Invoke-Check $check } | Should -Throw -ExpectedMessage "Health check failed for: stub*"
        }

        It "a wrong Host header" {
            { Invoke-Check @{ Name = "stub"; Url = "$Base/host-check"; HostHeader = "other.example.test"; JsonStatus = "healthy" } } |
                Should -Throw -ExpectedMessage "Health check failed*"
        }

        It "a refused connection" {
            { Invoke-Check @{ Name = "stub"; Url = "http://127.0.0.1:$ClosedPort/health"; Exact = "ok" } } |
                Should -Throw -ExpectedMessage "Health check failed for: stub*"
        }
    }

    Context "several checks" {
        It "names every failing check and still runs the passing ones" {
            $checks = @(
                @{ Name = "good"; Url = "$Base/json-healthy";   JsonStatus = "healthy" }
                @{ Name = "bad1"; Url = "$Base/exact-upper";    Exact = "ok" }
                @{ Name = "bad2"; Url = "$Base/json-root-array"; JsonStatus = "healthy" }
            )
            { Assert-Healthy -Checks $checks -Attempts 1 -DelaySeconds 0 6>$null } |
                Should -Throw -ExpectedMessage "Health check failed for: bad1, bad2.*"
        }

        It "retries until the attempts run out" {
            Mock Start-Sleep { }
            { Assert-Healthy -Checks @(@{ Name = "stub"; Url = "$Base/exact-upper"; Exact = "ok" }) -Attempts 3 -DelaySeconds 7 6>$null } |
                Should -Throw
            Should -Invoke Start-Sleep -Times 2 -Exactly -ParameterFilter { $Seconds -eq 7 }
        }
    }
}
