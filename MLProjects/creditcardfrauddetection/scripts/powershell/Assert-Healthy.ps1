<#
.SYNOPSIS
    Post-deploy health checks shared by the Docker deploy scripts (launch_docker.ps1, launch_docker_services.ps1).
    Dot-source it, then call Assert-Healthy. Each check must return HTTP 200, and its
    body must contain the check's Contains text, within the retry window, or the
    function throws. A bare 200 isn't enough: another app on the port can answer 200 for any
    path, so without a content check a wrong service on the port would still pass.

.EXAMPLE
    . (Join-Path $ProjectRoot "scripts\powershell\Assert-Healthy.ps1")
    Assert-Healthy -Checks @(
        @{ Name = "API"; Url = "http://localhost:8000/health"; Contains = '"status":"healthy"' },
        @{ Name = "UI";  Url = "http://localhost:8501/_stcore/health"; Contains = "ok" }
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
                $response = Invoke-WebRequest -Uri $check.Url -Headers $headers -UseBasicParsing -TimeoutSec 5 -MaximumRedirection 0 -ErrorAction Stop
                # Windows PowerShell returns a byte[] body for non-text content types; decode it
                $body = $response.Content
                if ($body -is [byte[]]) { $body = [Text.Encoding]::UTF8.GetString($body) }
                if ($response.StatusCode -ne 200) {
                    $lastError = "HTTP $($response.StatusCode)"
                } elseif ($check.ContainsKey("Contains") -and -not ([string]$body).Contains($check.Contains)) {
                    $lastError = "HTTP 200 but the body doesn't contain '$($check.Contains)' (wrong service?)"
                } else {
                    $ok = $true
                    break
                }
            } catch {
                $lastError = $_.Exception.Message
            }
            if ($i -lt $Attempts) { Start-Sleep -Seconds $DelaySeconds }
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
