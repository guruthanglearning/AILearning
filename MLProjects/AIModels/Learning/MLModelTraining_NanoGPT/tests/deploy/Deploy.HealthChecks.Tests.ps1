# Pester 5 tests for the health checks in deploy.ps1 (Test-Endpoint, Test-JsonField).
# Run under both Windows PowerShell 5.1 and PowerShell 7, from the project folder:
#   Invoke-Pester tests/deploy
# Needs Python 3.7+ for the stub server: $env:HEALTH_TEST_PYTHON, else the shared venv's
# python.exe, else "python" on PATH.
#
# Every HTTP case checks the status the stub actually served for its route, and failure
# cases check the reason Test-Endpoint returned, so a typo'd route or a stub returning
# the wrong response can't pass for the behaviour under test.

BeforeAll {
    $script:ProjectRoot = (Resolve-Path (Join-Path $PSScriptRoot "..\..")).Path
    # The deployment-config test expects the default ports: hide any overrides while
    # deploy.ps1 reads them, then put them back
    $savedPorts = @{ G = $env:NANOGPT_GRAFANA_PORT; P = $env:NANOGPT_PROMETHEUS_PORT }
    Remove-Item Env:NANOGPT_GRAFANA_PORT, Env:NANOGPT_PROMETHEUS_PORT -ErrorAction SilentlyContinue
    # Dot-sourcing loads the functions; deploy.ps1 skips Main when dot-sourced
    . (Join-Path $ProjectRoot "deploy.ps1")
    if ($savedPorts.G) { $env:NANOGPT_GRAFANA_PORT = $savedPorts.G }
    if ($savedPorts.P) { $env:NANOGPT_PROMETHEUS_PORT = $savedPorts.P }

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

    # A port that refuses connections: bound exclusively but never listening, held for the run
    $script:ClosedSocket = [Net.Sockets.Socket]::new([Net.Sockets.AddressFamily]::InterNetwork,
        [Net.Sockets.SocketType]::Stream, [Net.Sockets.ProtocolType]::Tcp)
    $ClosedSocket.ExclusiveAddressUse = $true
    $ClosedSocket.Bind([Net.IPEndPoint]::new([Net.IPAddress]::Loopback, 0))
    $script:ClosedPort = $ClosedSocket.LocalEndPoint.Port

    # How many times the stub has answered a path with a given HTTP status
    function script:Get-Served([string]$Path, [int]$Status) {
        $stats = Invoke-RestMethod "$Base/__served" -UseBasicParsing -TimeoutSec 5
        $prop = $stats.PSObject.Properties["$Path $Status"]
        if ($prop) { [int]$prop.Value } else { 0 }
    }

    # The two content rules exactly as Test-Deployment uses them
    $script:ExactHealthy = @{ Exact = "Healthy" }
    $script:GrafanaRule = @{ JsonField = "database"; JsonValue = "ok" }
    $script:PrometheusRule = @{ Exact = "Prometheus Server is Ready." }
}

AfterAll {
    if ($ClosedSocket) { $ClosedSocket.Dispose() }
    if ($Stub -and -not $Stub.HasExited) {
        Stop-Process -Id $Stub.Id -Force
        $Stub.WaitForExit(5000) | Out-Null
    }
    Remove-Item $StubOut, $StubErr -ErrorAction SilentlyContinue
}

Describe "Test-Deployment" {
    It "checks all five endpoints, in order, with the expected URLs and rules" {
        # Record the checks Test-Deployment really passes, instead of reading its source
        $script:Recorded = [Collections.Generic.List[string]]::new()
        Mock Test-Endpoint {
            $rule = ($Check.Keys | Where-Object { $_ -notin "Name", "Url" } | Sort-Object | ForEach-Object { "$_=$($Check[$_])" }) -join ";"
            $script:Recorded.Add("$($Check.Name)|$($Check.Url)|$rule")
            $null
        }
        Test-Deployment 6>$null
        $expected = @(
            "NanoGPT API|http://localhost:8080/health|Exact=Healthy"
            "NanoGPT Dashboard|http://localhost:5169/health|Exact=Healthy"
            "TorchSharp Inspector|http://localhost:8082/api/health|Exact=Healthy"
            "Grafana|http://localhost:3002/api/health|JsonField=database;JsonValue=ok"
            "Prometheus|http://localhost:9091/-/ready|Exact=Prometheus Server is Ready."
        )
        # Case-sensitive, element by element
        $Recorded.Count | Should -Be 5
        for ($i = 0; $i -lt 5; $i++) { $Recorded[$i] | Should -BeExactly $expected[$i] }
    }
}

Describe "Test-JsonField (unit)" {
    It "accepts <Case>" -ForEach @(
        @{ Case = "Grafana's health body";  Body = '{"commit": "abc", "database": "ok", "version": "11.0.0"}' }
        @{ Case = "a multiline object";     Body = "{`n  `"database`":`n    `"ok`"`n}`n" }
        @{ Case = "leading whitespace";     Body = "  `n{`"database`": `"ok`"}" }
    ) {
        Test-JsonField $Body "database" "ok" | Should -BeTrue
    }
    It "rejects <Case>" -ForEach @(
        @{ Case = "a failing database";                Body = '{"database": "failing"}' }
        @{ Case = "ok only in a nested object";        Body = '{"database": "error", "nested": {"database": "ok"}}' }
        @{ Case = "a nested field only";               Body = '{"detail": {"database": "ok"}}' }
        @{ Case = "a root array";                      Body = '[{"database": "ok"}]' }
        @{ Case = "trailing garbage";                  Body = '{"database": "ok"} garbage' }
        @{ Case = "two objects";                       Body = '{"database": "ok"}{"database": "ok"}' }
        @{ Case = "a key in a different case";         Body = '{"Database": "ok"}' }
        @{ Case = "a value in a different case";       Body = '{"database": "OK"}' }
        @{ Case = "a non-string value";                Body = '{"database": ["ok"]}' }
        @{ Case = "a NUL inside the value";            Body = '{"database": "o\u0000k"}' }
        @{ Case = "an empty object";                   Body = '{}' }
        @{ Case = "plain text";                        Body = 'ok' }
        @{ Case = "an empty body";                     Body = '' }
    ) {
        Test-JsonField $Body "database" "ok" | Should -BeFalse
    }
}

Describe "Test-Endpoint over HTTP" {
    Context "passes" {
        It "<Case>" -ForEach @(
            @{ Case = "Exact: body matches";                         Path = "/healthy";              Rule = "ExactHealthy" }
            @{ Case = "Exact: leading/trailing whitespace trimmed";  Path = "/healthy-padded";       Rule = "ExactHealthy" }
            @{ Case = "Exact: octet-stream (byte[]) body decoded";   Path = "/healthy-octet";        Rule = "ExactHealthy" }
            @{ Case = "Grafana: database ok";                        Path = "/grafana-ok";           Rule = "GrafanaRule" }
            @{ Case = "Grafana: multiline JSON";                     Path = "/grafana-ok-multiline"; Rule = "GrafanaRule" }
            @{ Case = "Grafana: octet-stream (byte[]) body decoded"; Path = "/grafana-octet";        Rule = "GrafanaRule" }
            @{ Case = "Prometheus: ready text";                      Path = "/prom-ready";           Rule = "PrometheusRule" }
        ) {
            $before = Get-Served $Path 200
            $check = @{ Name = "stub"; Url = "$Base$Path" } + (Get-Variable $Rule -ValueOnly)
            Test-Endpoint $check -Attempts 1 -DelaySeconds 0 | Should -BeNullOrEmpty
            Get-Served $Path 200 | Should -Be ($before + 1)
        }
    }

    Context "fails for the right reason" {
        It "<Case>" -ForEach @(
            @{ Case = "Exact: inner whitespace isn't trimmed";   Path = "/healthy-inner-space"; Rule = "ExactHealthy";   Status = 200; Reason = "^body isn't 'Healthy'$" }
            @{ Case = "Exact: case differs";                     Path = "/healthy-lower";       Rule = "ExactHealthy";   Status = 200; Reason = "^body isn't 'Healthy'$" }
            @{ Case = "Exact: NUL inside the body";              Path = "/healthy-nul";         Rule = "ExactHealthy";   Status = 200; Reason = "^body isn't 'Healthy'$" }
            @{ Case = "Exact: NUL at the end of the body";       Path = "/healthy-nul-end";     Rule = "ExactHealthy";   Status = 200; Reason = "^body isn't 'Healthy'$" }
            @{ Case = "HTTP 202 (a 2xx that isn't 200)";         Path = "/accepted";            Rule = "ExactHealthy";   Status = 202; Reason = "^HTTP 202$" }
            @{ Case = "HTTP 500 with a matching body";           Path = "/server-error";        Rule = "ExactHealthy";   Status = 500; Reason = "\(500\)|\b500 \(" }
            @{ Case = "HTTP 404";                                Path = "/missing";             Rule = "ExactHealthy";   Status = 404; Reason = "\(404\)|\b404 \(" }
            @{ Case = "Grafana: database failing";               Path = "/grafana-failing";     Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: ok only nested";                 Path = "/grafana-nested";      Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: nested field only";              Path = "/grafana-nested-only"; Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: root array";                     Path = "/grafana-array";       Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: trailing garbage";               Path = "/grafana-trailing";    Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: two objects";                    Path = "/grafana-two-objects"; Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: key case differs";               Path = "/grafana-key-case";    Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: value case differs";             Path = "/grafana-value-case";  Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: non-string value";               Path = "/grafana-non-string";  Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: NUL inside the value";           Path = "/grafana-nul";         Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Grafana: text body";                      Path = "/grafana-text";        Rule = "GrafanaRule";    Status = 200; Reason = "^JSON field 'database' isn't 'ok'$" }
            @{ Case = "Prometheus: not ready";                   Path = "/prom-not-ready";      Rule = "PrometheusRule"; Status = 200; Reason = "^body isn't 'Prometheus Server is Ready\.'$" }
            @{ Case = "Prometheus: ready text with a prefix";    Path = "/prom-ready-prefixed"; Rule = "PrometheusRule"; Status = 200; Reason = "^body isn't 'Prometheus Server is Ready\.'$" }
        ) {
            $before = Get-Served $Path $Status
            $check = @{ Name = "stub"; Url = "$Base$Path" } + (Get-Variable $Rule -ValueOnly)
            Test-Endpoint $check -Attempts 1 -DelaySeconds 0 | Should -Match $Reason
            Get-Served $Path $Status | Should -Be ($before + 1)
        }

        It "a redirect isn't followed: /redirect answered 302 and the target is never requested" {
            $redirects = Get-Served "/redirect" 302
            $targets = Get-Served "/redirect-target" 200
            $problem = Test-Endpoint @{ Name = "stub"; Url = "$Base/redirect"; Exact = "Healthy" } -Attempts 1 -DelaySeconds 0
            # Windows PowerShell reports a blocked redirect with a generic message; PowerShell 7 names the 302
            $problem | Should -Match "\b302 \(|Operation is not valid due to the current state of the object"
            Get-Served "/redirect" 302 | Should -Be ($redirects + 1)
            Get-Served "/redirect-target" 200 | Should -Be $targets
        }

        It "a refused connection" {
            $problem = Test-Endpoint @{ Name = "stub"; Url = "http://127.0.0.1:$ClosedPort/health"; Exact = "Healthy" } -Attempts 1 -DelaySeconds 0
            # Windows PowerShell: "Unable to connect..."; PowerShell 7: "...actively refused it"
            $problem | Should -Match "Unable to connect to the remote server|actively refused"
        }
    }

    Context "retries" {
        It "makes exactly -Attempts requests, sleeping between them" {
            Mock Start-Sleep { }
            $before = Get-Served "/retry-count" 200
            $problem = Test-Endpoint @{ Name = "stub"; Url = "$Base/retry-count"; Exact = "Healthy" } -Attempts 3 -DelaySeconds 7
            $problem | Should -Be "body isn't 'Healthy'"
            Get-Served "/retry-count" 200 | Should -Be ($before + 3)
            Should -Invoke Start-Sleep -Times 2 -Exactly
            Should -Invoke Start-Sleep -Times 2 -Exactly -ParameterFilter { $Seconds -eq 7 }
        }

        It "defaults to 12 attempts, 5 s apart" {
            Mock Start-Sleep { }
            $before = Get-Served "/retry-count" 200
            Test-Endpoint @{ Name = "stub"; Url = "$Base/retry-count"; Exact = "Healthy" } | Should -Be "body isn't 'Healthy'"
            Get-Served "/retry-count" 200 | Should -Be ($before + 12)
            Should -Invoke Start-Sleep -Times 11 -Exactly
            Should -Invoke Start-Sleep -Times 11 -Exactly -ParameterFilter { $Seconds -eq 5 }
        }
    }
}
