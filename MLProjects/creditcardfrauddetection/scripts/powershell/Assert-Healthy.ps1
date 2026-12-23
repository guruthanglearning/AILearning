<#
.SYNOPSIS
    Post-deploy health checks shared by the Docker deploy scripts (launch_docker.ps1, launch_docker_services.ps1).
    Dot-source it, then call Assert-Healthy. Each check must return HTTP 200 with a body
    that passes its content rule, within the retry window, or the function throws.
    A bare 200 isn't enough: another app on the port can answer 200 for any
    path. Give each check one content rule:
      Exact      - the trimmed body must equal this text (e.g. Streamlit's "ok")
      JsonStatus - the body must be JSON whose top-level "status" equals this value
    Each check makes 20 attempts 3 s apart, each with a 5 s timeout: about a minute
    when the port refuses at once, up to about 2.5 minutes when requests time out.

.EXAMPLE
    . (Join-Path $ProjectRoot "scripts\powershell\Assert-Healthy.ps1")
    Assert-Healthy -Checks @(
        @{ Name = "API"; Url = "http://localhost:8000/health";         JsonStatus = "healthy" },
        @{ Name = "UI";  Url = "http://localhost:8501/_stcore/health"; Exact = "ok" }
    )
#>

function Test-JsonStatus([string]$Body, [string]$Expected) {
    # Only a JSON object qualifies; PowerShell 7 can unwrap a one-element array [ {...} ]
    if (-not $Body.TrimStart().StartsWith('{')) { return $false }
    try { $json = $Body | ConvertFrom-Json } catch { return $false }
    # Case-sensitive key, and the value must be a real string (not ["healthy"] or {"Status":...})
    if ($null -eq $json -or -not ($json.PSObject.Properties.Name -ccontains "status")) { return $false }
    return ($json.status -is [string]) -and ($json.status -ceq $Expected)
}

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
                } elseif ($check.ContainsKey("Exact") -and ([string]$body).Trim() -cne $check.Exact) {
                    $lastError = "HTTP 200 but the body isn't '$($check.Exact)' (wrong service?)"
                } elseif ($check.ContainsKey("JsonStatus") -and -not (Test-JsonStatus -Body ([string]$body) -Expected $check.JsonStatus)) {
                    $lastError = "HTTP 200 but the JSON top-level status isn't '$($check.JsonStatus)' (wrong service?)"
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
