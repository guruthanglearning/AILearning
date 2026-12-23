# Pester 5 tests for scripts/powershell/Assert-Healthy.ps1. Run under both Windows
# PowerShell 5.1 and PowerShell 7 (they parse JSON and report HTTP errors differently):
#   Invoke-Pester tests/powershell                 (from the project root)
# Needs Python 3.7+ for the stub server: $env:HEALTH_TEST_PYTHON, else the shared venv's
# python.exe, else "python" on PATH.
#
# Negative cases assert *why* the helper failed (its printed reason), and the stub
# counts requests per path, so a typo'd route or an unexpected transport error can't
# pass for the behaviour under test.

BeforeAll {
    $script:ProjectRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
    . (Join-Path $ProjectRoot "scripts\powershell\Assert-Healthy.ps1")

    $shared = "D:\Study\AILearning\shared_Environment\Scripts\python.exe"
    $python = if ($env:HEALTH_TEST_PYTHON) { $env:HEALTH_TEST_PYTHON } elseif (Test-Path $shared) { $shared } else { "python" }

    $script:StubOut = [IO.Path]::GetTempFileName()
    $script:StubErr = [IO.Path]::GetTempFileName()
    $serverScript = Join-Path $PSScriptRoot "health_stub_server.py"
    # Start-Process joins arguments into one command line, so quote the path
    $script:Stub = Start-Process -FilePath $python -ArgumentList @("-u", "`"$serverScript`"") `
        -RedirectStandardOutput $StubOut -RedirectStandardError $StubErr -NoNewWindow -PassThru
    $port = $null
    for ($i = 0; $i -lt 100 -and -not $port; $i++) {
        Start-Sleep -Milliseconds 100
        if ($Stub.HasExited) { break }
        $first = Get-Content $StubOut -TotalCount 1 -ErrorAction SilentlyContinue
        if ($first -match '^\d+$') { $port = [int]$first }
    }
    if (-not $port -or $Stub.HasExited) { throw "Stub server didn't start: $(Get-Content -Raw $StubErr)" }
    $script:Base = "http://127.0.0.1:$port"

    # A port that refuses connections: bound exclusively but never listening, and held
    # for the whole run so no other process can take it
    $script:ClosedSocket = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::InterNetwork,
        [Net.Sockets.SocketType]::Stream, [Net.Sockets.ProtocolType]::Tcp)
    $ClosedSocket.ExclusiveAddressUse = $true
    $ClosedSocket.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $script:ClosedPort = $ClosedSocket.LocalEndPoint.Port

    # Runs Assert-Healthy and returns what it printed and the error it threw (or $null)
    function script:Invoke-Checks([hashtable[]]$Checks, [int]$Attempts = 1, [int]$DelaySeconds = 0) {
        $lines = @(& {
            try { Assert-Healthy -Checks $Checks -Attempts $Attempts -DelaySeconds $DelaySeconds }
            catch { "THROWN: $($_.Exception.Message)" }
        } 6>&1 | ForEach-Object { [string]$_ })
        $thrown = @($lines | Where-Object { $_.StartsWith("THROWN: ") })
        [pscustomobject]@{
            Output = ($lines | Where-Object { -not $_.StartsWith("THROWN: ") }) -join "`n"
            Error  = if ($thrown) { $thrown[0].Substring(8) } else { $null }
        }
    }

    # How many times the stub has served a path
    function script:Get-Hits([string]$Path) {
        $stats = Invoke-RestMethod "$Base/__stats" -UseBasicParsing -TimeoutSec 5
        $prop = $stats.PSObject.Properties[$Path]
        if ($prop) { [int]$prop.Value } else { 0 }
    }
}

AfterAll {
    if ($ClosedSocket) { $ClosedSocket.Dispose() }
    if ($Stub -and -not $Stub.HasExited) {
        Stop-Process -Id $Stub.Id -Force
        $Stub.WaitForExit(5000) | Out-Null
    }
    Remove-Item $StubOut, $StubErr -ErrorAction SilentlyContinue
}

Describe "Test-JsonStatus (unit)" {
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
            $before = Get-Hits $Path
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base$Path" } + $Rule)
            $r.Error | Should -BeNullOrEmpty
            $r.Output | Should -Match "OK   stub"
            Get-Hits $Path | Should -Be ($before + 1)
        }

        It "sends the HostHeader as the Host header" {
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base/host-check"; HostHeader = "api.example.test"; JsonStatus = "healthy" })
            $r.Error | Should -BeNullOrEmpty
        }
    }

    Context "fails for the right reason" {
        # Content failures must report the content rule, not a transport error, so a
        # misspelled route (404) can't pass for them
        It "<Case>" -ForEach @(
            @{ Case = "Exact: case differs";             Path = "/exact-upper";       Rule = @{ Exact = "ok" };            Reason = "body isn't 'ok'" }
            @{ Case = "Exact: JSON body isn't the text"; Path = "/json-healthy";      Rule = @{ Exact = "ok" };            Reason = "body isn't 'ok'" }
            @{ Case = "JsonStatus: different status";    Path = "/json-unhealthy";    Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "JsonStatus: key case differs";    Path = "/json-key-case";     Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "JsonStatus: value case differs";  Path = "/json-value-case";   Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "JsonStatus: non-string status";   Path = "/json-non-string";   Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "JsonStatus: root array";          Path = "/json-root-array";   Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "JsonStatus: nested status only";  Path = "/json-nested";       Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "JsonStatus: invalid JSON";        Path = "/json-invalid";      Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "JsonStatus: empty object";        Path = "/json-empty-object"; Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "JsonStatus: text body";           Path = "/exact-ok";          Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't" }
            @{ Case = "HTTP 500 with a matching body";   Path = "/server-error";      Rule = @{ JsonStatus = "healthy" }; Reason = "500" }
            @{ Case = "HTTP 404";                        Path = "/missing";           Rule = @{ Exact = "ok" };            Reason = "404" }
        ) {
            $before = Get-Hits $Path
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base$Path" } + $Rule)
            $r.Error | Should -BeLike "Health check failed for: stub*"
            $r.Output | Should -Match ("FAIL stub .*" + [regex]::Escape($Reason))
            Get-Hits $Path | Should -Be ($before + 1)
        }

        It "a redirect isn't followed: the target is never requested" {
            $redirects = Get-Hits "/redirect"
            $targets = Get-Hits "/redirect-target"
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base/redirect"; JsonStatus = "healthy" })
            $r.Error | Should -BeLike "Health check failed for: stub*"
            Get-Hits "/redirect" | Should -Be ($redirects + 1)
            Get-Hits "/redirect-target" | Should -Be $targets
        }

        It "a wrong Host header" {
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base/host-check"; HostHeader = "other.example.test"; JsonStatus = "healthy" })
            $r.Error | Should -BeLike "Health check failed for: stub*"
            $r.Output | Should -Match "JSON top-level status isn't"
        }

        It "a refused connection" {
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "http://127.0.0.1:$ClosedPort/health"; Exact = "ok" })
            $r.Error | Should -BeLike "Health check failed for: stub*"
            # Windows PowerShell: "Unable to connect..."; PowerShell 7: "...actively refused it"
            $r.Output | Should -Match "Unable to connect to the remote server|actively refused"
        }
    }

    Context "several checks and retries" {
        It "runs every check and names each failing one" {
            $good = Get-Hits "/multi-good"
            $r = Invoke-Checks @(
                @{ Name = "good"; Url = "$Base/multi-good";      JsonStatus = "healthy" }
                @{ Name = "bad1"; Url = "$Base/exact-upper";     Exact = "ok" }
                @{ Name = "bad2"; Url = "$Base/json-root-array"; JsonStatus = "healthy" }
            )
            $r.Error | Should -BeLike "Health check failed for: bad1, bad2.*"
            $r.Output | Should -Match "OK   good"
            Get-Hits "/multi-good" | Should -Be ($good + 1)
        }

        It "makes exactly -Attempts requests, sleeping between them" {
            Mock Start-Sleep { }
            $before = Get-Hits "/retry-count"
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base/retry-count"; Exact = "ok" }) -Attempts 3 -DelaySeconds 7
            $r.Error | Should -BeLike "Health check failed for: stub*"
            Get-Hits "/retry-count" | Should -Be ($before + 3)
            Should -Invoke Start-Sleep -Times 2 -Exactly -ParameterFilter { $Seconds -eq 7 }
        }
    }
}
