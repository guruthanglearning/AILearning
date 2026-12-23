# Pester 5 tests for scripts/powershell/Assert-Healthy.ps1. Run under both Windows
# PowerShell 5.1 and PowerShell 7 (they parse JSON and report HTTP errors differently):
#   Invoke-Pester tests/powershell                 (from the project root)
# Needs Python 3.7+ for the stub server: $env:HEALTH_TEST_PYTHON, else the shared venv's
# python.exe, else "python" on PATH.
#
# Every HTTP case checks the status the stub actually served for its route, and
# negative cases also check *why* the helper failed (its printed reason), so a typo'd
# route or a stub returning the wrong response can't pass for the behaviour under test.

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

    # How many times the stub has served a path (any status)
    function script:Get-Hits([string]$Path) {
        $stats = Invoke-RestMethod "$Base/__stats" -UseBasicParsing -TimeoutSec 5
        $prop = $stats.PSObject.Properties[$Path]
        if ($prop) { [int]$prop.Value } else { 0 }
    }

    # How many times the stub has answered a path with a given HTTP status
    function script:Get-Served([string]$Path, [int]$Status) {
        $stats = Invoke-RestMethod "$Base/__served" -UseBasicParsing -TimeoutSec 5
        $prop = $stats.PSObject.Properties["$Path $Status"]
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
            $before = Get-Served $Path 200
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base$Path" } + $Rule)
            $r.Error | Should -BeNullOrEmpty
            $r.Output | Should -Match "OK   stub"
            Get-Served $Path 200 | Should -Be ($before + 1)
        }

        It "sends the HostHeader as the Host header" {
            $before = Get-Served "/host-check" 200
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base/host-check"; HostHeader = "api.example.test"; JsonStatus = "healthy" })
            $r.Error | Should -BeNullOrEmpty
            Get-Served "/host-check" 200 | Should -Be ($before + 1)
        }
    }

    Context "fails for the right reason" {
        # Content failures must report the content rule, not a transport error, so a
        # misspelled route (404) can't pass for them
        It "<Case>" -ForEach @(
            @{ Case = "Exact: case differs";             Path = "/exact-upper";       Rule = @{ Exact = "ok" };            Reason = "body isn't 'ok'"; Status = 200 }
            @{ Case = "Exact: JSON body isn't the text"; Path = "/json-healthy";      Rule = @{ Exact = "ok" };            Reason = "body isn't 'ok'"; Status = 200 }
            @{ Case = "JsonStatus: different status";    Path = "/json-unhealthy";    Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "JsonStatus: key case differs";    Path = "/json-key-case";     Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "JsonStatus: value case differs";  Path = "/json-value-case";   Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "JsonStatus: non-string status";   Path = "/json-non-string";   Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "JsonStatus: root array";          Path = "/json-root-array";   Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "JsonStatus: nested status only";  Path = "/json-nested";       Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "JsonStatus: invalid JSON";        Path = "/json-invalid";      Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "JsonStatus: empty object";        Path = "/json-empty-object"; Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "JsonStatus: text body";           Path = "/exact-ok";          Rule = @{ JsonStatus = "healthy" }; Reason = "JSON top-level status isn't"; Status = 200 }
            @{ Case = "HTTP 500 with a matching body";   Path = "/server-error";      Rule = @{ JsonStatus = "healthy" }; Reason = "500"; Status = 500 }
            @{ Case = "HTTP 404";                        Path = "/missing";           Rule = @{ Exact = "ok" };            Reason = "404"; Status = 404 }
        ) {
            $before = Get-Served $Path $Status
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base$Path" } + $Rule)
            $r.Error | Should -BeLike "Health check failed for: stub*"
            # An HTTP status is matched in the error's own format, "(500)" on Windows PowerShell
            # and "500 (" on PowerShell 7, so digits in the port can't satisfy it
            $pattern = if ($Reason -match '^\d+$') { "\($Reason\)|\b$Reason \(" } else { [regex]::Escape($Reason) }
            $r.Output | Should -Match ("FAIL stub .*(" + $pattern + ")")
            Get-Served $Path $Status | Should -Be ($before + 1)
        }

        It "a redirect isn't followed: /redirect answered 302 and the target is never requested" {
            $redirects = Get-Served "/redirect" 302
            $targets = Get-Hits "/redirect-target"
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base/redirect"; JsonStatus = "healthy" })
            $r.Error | Should -BeLike "Health check failed for: stub*"
            # Windows PowerShell reports a blocked redirect with a generic message; PowerShell 7 names the 302
            $r.Output | Should -Match "FAIL stub .*(\b302 \(|Operation is not valid due to the current state of the object)"
            Get-Served "/redirect" 302 | Should -Be ($redirects + 1)
            Get-Hits "/redirect-target" | Should -Be $targets
        }

        It "a wrong Host header" {
            $before = Get-Served "/host-check" 200
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base/host-check"; HostHeader = "other.example.test"; JsonStatus = "healthy" })
            $r.Error | Should -BeLike "Health check failed for: stub*"
            $r.Output | Should -Match "FAIL stub .*JSON top-level status isn't"
            Get-Served "/host-check" 200 | Should -Be ($before + 1)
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
            $good = Get-Served "/multi-good" 200
            $r = Invoke-Checks @(
                @{ Name = "good"; Url = "$Base/multi-good";      JsonStatus = "healthy" }
                @{ Name = "bad1"; Url = "$Base/exact-upper";     Exact = "ok" }
                @{ Name = "bad2"; Url = "$Base/json-root-array"; JsonStatus = "healthy" }
            )
            $r.Error | Should -BeLike "Health check failed for: bad1, bad2.*"
            $r.Output | Should -Match "OK   good"
            $r.Output | Should -Match "FAIL bad1 .*body isn't 'ok'"
            $r.Output | Should -Match "FAIL bad2 .*JSON top-level status isn't"
            Get-Served "/multi-good" 200 | Should -Be ($good + 1)
        }

        It "makes exactly -Attempts requests, sleeping between them" {
            Mock Start-Sleep { }
            $before = Get-Served "/retry-count" 200
            $r = Invoke-Checks @(@{ Name = "stub"; Url = "$Base/retry-count"; Exact = "ok" }) -Attempts 3 -DelaySeconds 7
            $r.Error | Should -BeLike "Health check failed for: stub*"
            $r.Output | Should -Match "FAIL stub .*body isn't 'ok'"
            Get-Served "/retry-count" 200 | Should -Be ($before + 3)
            Should -Invoke Start-Sleep -Times 2 -Exactly -ParameterFilter { $Seconds -eq 7 }
        }
    }
}
