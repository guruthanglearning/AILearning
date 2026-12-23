# Deploy the backend and frontend to both local Kubernetes clusters and verify them.
# Run from the StockRecommendationPlatform directory.
#
#   .\k8s\deploy.ps1                    # build images, roll out to both clusters, verify
#   .\k8s\deploy.ps1 -SkipBuild         # reuse the current images
#   .\k8s\deploy.ps1 -ApplyManifests    # also `kubectl apply -k k8s\` (when k8s\ changed)
#   .\k8s\deploy.ps1 -Clusters docker-desktop
#
# Exits 1 if the build, an image load, a manifest apply, a rollout, or any health check
# fails, so a zero exit means both clusters are serving the new images. First-time setup
# (namespace, secret) is in the README's Kubernetes section; this script expects it done.

param(
    [switch]$SkipBuild,
    [switch]$ApplyManifests,
    [ValidateSet("docker-desktop", "kind-stockresearch")]
    [string[]]$Clusters = @("docker-desktop", "kind-stockresearch")
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $PSScriptRoot
$Namespace = "stockresearch"
$KindCluster = "stockresearch"
$Images = @("stockresearch-backend:latest", "stockresearch-frontend:k8s")

# Health checks per cluster. Docker Desktop is reached through ingress-nginx with Host
# headers (no hosts-file entries needed); kind through its NodePorts, which wslrelay
# forwards on this machine. The kind frontend image calls the Docker Desktop API (its
# NEXT_PUBLIC_API_URL is baked in at build time), so the kind check on the frontend only
# proves it renders; the kind backend is verified through its own NodePort.
$HealthChecks = @{
    "docker-desktop" = @(
        @{ Name = "backend";  Url = "http://localhost/healthz"; HostHeader = "api.stockresearch.local"; JsonStatus = "ok" },
        @{ Name = "frontend"; Url = "http://localhost/";        HostHeader = "app.stockresearch.local"; Title = "StockResearch Platform" }
    )
    "kind-stockresearch" = @(
        @{ Name = "backend";  Url = "http://localhost:30810/healthz"; JsonStatus = "ok" },
        @{ Name = "frontend"; Url = "http://localhost:30300/";        Title = "StockResearch Platform" }
    )
}

function Invoke-Native {
    param([string]$What, [scriptblock]$Command)
    # Native tools (kind, kubectl) write progress to stderr; with "Stop" Windows PowerShell
    # can turn that into a terminating error, so judge them by exit code alone.
    $ErrorActionPreference = 'Continue'
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

# True if the body is a JSON object whose top-level "status" is exactly the expected string
function Test-JsonStatus([string]$Body, [string]$Expected) {
    if (-not $Body.TrimStart().StartsWith('{')) { return $false }
    try { $json = $Body | ConvertFrom-Json } catch { return $false }
    if (-not @($json.PSObject.Properties.Name | Where-Object { [string]::Equals($_, "status", [StringComparison]::Ordinal) })) { return $false }
    return ($json.status -is [string]) -and [string]::Equals($json.status, $Expected, [StringComparison]::Ordinal)
}

# One check must answer exactly HTTP 200 (redirects not followed) with the expected
# content within about a minute (12 attempts, 5 s apart). Returns $null or the problem.
function Test-Endpoint([hashtable]$Check) {
    $headers = @{}
    if ($Check.ContainsKey("HostHeader")) { $headers["Host"] = $Check.HostHeader }
    $last = "no response"
    for ($i = 1; $i -le 12; $i++) {
        try {
            $r = Invoke-WebRequest -Uri $Check.Url -Headers $headers -UseBasicParsing -TimeoutSec 5 -MaximumRedirection 0 -ErrorAction Stop
            $body = $r.Content
            if ($body -is [byte[]]) { $body = [Text.Encoding]::UTF8.GetString($body) }
            $body = [string]$body
            if ($r.StatusCode -ne 200) {
                $last = "HTTP $($r.StatusCode)"
            } elseif ($Check.ContainsKey("JsonStatus") -and -not (Test-JsonStatus $body $Check.JsonStatus)) {
                $last = "body isn't JSON with status '$($Check.JsonStatus)'"
            } elseif ($Check.ContainsKey("Title") -and -not $body.Contains("<title>$($Check.Title)</title>")) {
                $last = "page title isn't '$($Check.Title)'"
            } else {
                return $null
            }
        } catch {
            $last = $_.Exception.Message
        }
        if ($i -lt 12) { Start-Sleep -Seconds 5 }
    }
    return $last
}

Set-Location $ProjectRoot

# 0. Every requested context must exist, with the namespace and secret already set up
$known = @(& kubectl config get-contexts -o name)
foreach ($ctx in $Clusters) {
    if (-not ($known -ccontains $ctx)) { throw "kubectl context '$ctx' not found. Known: $($known -join ', ')" }
    $null = & { $ErrorActionPreference = 'Continue'; kubectl --context $ctx -n $Namespace get secret stockresearch-secret -o name 2>$null }
    if ($LASTEXITCODE -ne 0) {
        throw "Cluster '$ctx' has no '$Namespace/stockresearch-secret'. Do the one-time setup in the README's Kubernetes section first."
    }
}

# 1. Build both images (build.ps1 exits non-zero if either build fails)
if (-not $SkipBuild) {
    Write-Host "==> Building images" -ForegroundColor Cyan
    Invoke-Native "k8s\build.ps1" { powershell -NoProfile -ExecutionPolicy Bypass -File (Join-Path $PSScriptRoot "build.ps1") }
}

$failed = @()
foreach ($ctx in $Clusters) {
    Write-Host "`n==> $ctx" -ForegroundColor Cyan

    # 2. kind runs its own containerd, so it needs the images loaded into it
    if ($ctx -eq "kind-stockresearch") {
        Invoke-Native "kind load docker-image" { kind load docker-image @Images --name $KindCluster }
    }

    # 3. Optional manifest apply, then restart so pods pick up the new :latest images
    if ($ApplyManifests) {
        Invoke-Native "kubectl apply -k k8s (on $ctx)" { kubectl --context $ctx apply -k (Join-Path $ProjectRoot "k8s") }
    }
    Invoke-Native "rollout restart (on $ctx)" { kubectl --context $ctx -n $Namespace rollout restart deploy/backend deploy/frontend }
    foreach ($deploy in "backend", "frontend") {
        Invoke-Native "rollout status deploy/$deploy (on $ctx)" { kubectl --context $ctx -n $Namespace rollout status "deploy/$deploy" --timeout=300s }
    }

    # 4. Health checks with content
    foreach ($check in $HealthChecks[$ctx]) {
        $problem = Test-Endpoint $check
        if ($null -eq $problem) {
            Write-Host "  OK   $($check.Name) ($($check.Url))" -ForegroundColor Green
        } else {
            Write-Host "  FAIL $($check.Name) ($($check.Url)): $problem" -ForegroundColor Red
            $failed += "$ctx/$($check.Name)"
        }
    }
}

if ($failed.Count -gt 0) {
    Write-Host "`nDeployment is not healthy: $($failed -join ', ')" -ForegroundColor Red
    exit 1
}
Write-Host "`nDeployed and verified on: $($Clusters -join ', ')" -ForegroundColor Green
Write-Host "Open in Edge: http://app.stockresearch.local" -ForegroundColor Gray
