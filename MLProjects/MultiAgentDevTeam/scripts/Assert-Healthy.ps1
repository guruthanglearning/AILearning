<#
.SYNOPSIS
    Post-deploy health checks shared by the deploy scripts. Dot-source it, then call
    Assert-Healthy. Each check must return HTTP 200 within the retry window, or the
    function throws, so the calling script stops with a failing exit code instead of
    reporting a deployment that isn't actually serving.

.EXAMPLE
    . (Join-Path $PSScriptRoot "Assert-Healthy.ps1")
    Assert-Healthy -Checks @(
        @{ Name = "API"; Url = "http://localhost:5000/health" },
        @{ Name = "UI";  Url = "http://localhost/"; HostHeader = "app.multiagentdevteam.local" }
    )
#>

function Assert-Healthy {
    param(
        [Parameter(Mandatory)] [hashtable[]]$Checks,
        [int]$Attempts = 20,
        [int]$DelaySeconds = 3
    )

    $failed = @()
    foreach ($check in $Checks) {
        $headers = @{}
        if ($check.ContainsKey("HostHeader")) { $headers["Host"] = $check.HostHeader }
        $label = if ($check.ContainsKey("HostHeader")) { "$($check.Name) ($($check.HostHeader))" } else { $check.Name }

        $ok = $false
        $lastError = "no response"
        for ($i = 1; $i -le $Attempts -and -not $ok; $i++) {
            try {
                $response = Invoke-WebRequest -Uri $check.Url -Headers $headers -UseBasicParsing -TimeoutSec 5
                if ($response.StatusCode -eq 200) { $ok = $true; break }
                $lastError = "HTTP $($response.StatusCode)"
            } catch {
                $lastError = $_.Exception.Message
            }
            Start-Sleep -Seconds $DelaySeconds
        }

        if ($ok) {
            Write-Host "  OK   $label -> $($check.Url)" -ForegroundColor Green
        } else {
            Write-Host "  FAIL $label -> $($check.Url): $lastError" -ForegroundColor Red
            $failed += $label
        }
    }

    if ($failed.Count -gt 0) {
        throw "Health check failed for: $($failed -join ', '). The deployment is not serving."
    }
}
