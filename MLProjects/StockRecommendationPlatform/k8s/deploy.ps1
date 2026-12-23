# Deploy the backend and frontend to both local Kubernetes clusters and verify them.
# Run from the StockRecommendationPlatform directory.
#
#   .\k8s\deploy.ps1                    # build images, roll out to both clusters, verify
#   .\k8s\deploy.ps1 -SkipBuild         # reuse the current images
#   .\k8s\deploy.ps1 -ApplyManifests    # also `kubectl apply -k k8s\` (when k8s\ changed)
#   .\k8s\deploy.ps1 -Clusters docker-desktop
#
# Exits 1 if a required tool is missing, or the build, an image load, a manifest apply,
# a rollout, the image check or any health check fails. A zero exit means every running
# backend/frontend pod uses the image this run built (Docker Desktop) or loaded (kind),
# and the health endpoints answer. First-time setup (namespace, secret, ingress-nginx on
# Docker Desktop) is in the README's Kubernetes section; this script expects it done.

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
    # can turn that into a terminating error, so judge them by exit code alone. The exit
    # code is reset first, so a command that never ran can't inherit an earlier success.
    $ErrorActionPreference = 'Continue'
    $global:LASTEXITCODE = -1
    & $Command
    if ($LASTEXITCODE -ne 0) { throw "$What failed (exit code $LASTEXITCODE)." }
}

# Runs a native command and returns its stdout lines only; stderr (warnings, progress)
# is kept apart so it can never pass for output, and a non-zero exit throws with it.
function Invoke-Captured {
    param([string]$What, [scriptblock]$Command)
    $errFile = [IO.Path]::GetTempFileName()
    try {
        $ErrorActionPreference = 'Continue'
        $global:LASTEXITCODE = -1
        $out = @(& $Command 2>$errFile | ForEach-Object { [string]$_ })
        $code = $LASTEXITCODE
        if ($code -ne 0) {
            $err = (Get-Content -Raw $errFile -ErrorAction SilentlyContinue)
            throw "$What failed (exit code $code): $err"
        }
        return ,$out
    } finally {
        Remove-Item $errFile -ErrorAction SilentlyContinue
    }
}

# True if the body is a JSON object whose top-level "status" is exactly the expected string
function Test-JsonStatus([string]$Body, [string]$Expected) {
    if (-not $Body.TrimStart().StartsWith('{')) { return $false }
    try { $json = $Body | ConvertFrom-Json } catch { return $false }
    foreach ($p in @($json.PSObject.Properties)) {
        if ([string]::Equals($p.Name, "status", [StringComparison]::Ordinal)) {
            return ($p.Value -is [string]) -and [string]::Equals($p.Value, $Expected, [StringComparison]::Ordinal)
        }
    }
    return $false
}

# One check must answer exactly HTTP 200 (redirects not followed) with the expected
# content: 12 attempts, 5 s apart, 5 s timeout each (about a minute; up to 2 minutes if
# requests time out). The title check is a literal smoke check for the Next.js page's
# <title> element as rendered today. Returns $null or the problem.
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

# The image each running (not terminating) pod of a deployment uses must be the one this
# run produced. A pod's imageID ends in a full sha256 hash: on Docker Desktop the local
# image ID or one of its repo digests; on kind the node's image ID for the tag (which `kind load` just set) or, when
# the node recorded one, its repo digest. Matching a whole 64-hex hash can't hit another image.
function Assert-ImageFresh([string]$Context, [string]$Deploy, [string]$Image) {
    if ($Context -eq "kind-stockresearch") {
        $raw = Invoke-Captured "crictl inspecti $Image on the kind node" { docker exec "$KindCluster-control-plane" crictl inspecti -o json "docker.io/library/$Image" }
        $status = (($raw -join "`n") | ConvertFrom-Json).status
        $expected = @([string]$status.id) + @(@($status.repoDigests) | Where-Object { $_ } | ForEach-Object { ($_ -split "@")[-1] })
    } else {
        # The runtime may report the image ID or a repo digest, so accept either
        $raw = Invoke-Captured "docker image inspect $Image" { docker image inspect $Image --format "{{.Id}}{{range .RepoDigests}} {{.}}{{end}}" }
        $expected = @((($raw -join " ") -split "\s+") | Where-Object { $_ } | ForEach-Object { ($_ -split "@")[-1] })
    }
    $expected = @($expected | Where-Object { $_ -cmatch '^sha256:[0-9a-f]{64}$' })
    if (-not $expected) { throw "No image hash found for $Image on $Context." }
    $raw = Invoke-Captured "kubectl get pods -l app=$Deploy (on $Context)" { kubectl --context $Context -n $Namespace get pods -l "app=$Deploy" -o json }
    $pods = @((($raw -join "`n") | ConvertFrom-Json).items) |
        Where-Object { -not $_.metadata.PSObject.Properties['deletionTimestamp'] -and $_.status.phase -eq "Running" }
    if (-not $pods) { throw "No running $Deploy pods on $Context." }
    foreach ($pod in @($pods)) {
        # The app container (named like the deployment) must be reported; every container
        # in the pod must then run the new image
        $statuses = @()
        if ($pod.status.PSObject.Properties['containerStatuses']) { $statuses = @($pod.status.containerStatuses) }
        if (-not @($statuses | Where-Object { [string]::Equals([string]$_.name, $Deploy, [StringComparison]::Ordinal) })) {
            throw "$Context pod $($pod.metadata.name) reports no '$Deploy' container status."
        }
        foreach ($cs in $statuses) {
            $imageId = [string]$cs.imageID
            if (-not @($expected | Where-Object { $imageId.EndsWith($_, [StringComparison]::Ordinal) })) {
                throw "$Context pod $($pod.metadata.name) runs $imageId, not the new $Image ($($expected -join ' or '))."
            }
        }
    }
}

# 0. Required tools exist (a missing one must not look like a success), and every
#    requested context exists with the namespace and secret already set up
$tools = @("docker", "kubectl")
if ($Clusters -contains "kind-stockresearch") { $tools += "kind" }
foreach ($tool in $tools) { $null = Get-Command $tool -CommandType Application -ErrorAction Stop }

$known = Invoke-Captured "kubectl config get-contexts" { kubectl config get-contexts -o name }
foreach ($ctx in $Clusters) {
    if (-not ($known -ccontains $ctx)) { throw "kubectl context '$ctx' not found. Known: $($known -join ', ')" }
    $out = Invoke-Captured "Checking the secret on cluster '$ctx'" { kubectl --context $ctx -n $Namespace get secret stockresearch-secret --ignore-not-found -o name }
    if (-not ($out | Where-Object { [string]::Equals($_.Trim(), "secret/stockresearch-secret", [StringComparison]::Ordinal) })) {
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

    # 4. Every running pod uses the new image
    $imageFor = @{ backend = $Images[0]; frontend = $Images[1] }
    foreach ($deploy in "backend", "frontend") {
        try {
            Assert-ImageFresh $ctx $deploy $imageFor[$deploy]
            Write-Host "  OK   $deploy pods run the new image" -ForegroundColor Green
        } catch {
            Write-Host "  FAIL $deploy image: $($_.Exception.Message)" -ForegroundColor Red
            $failed += "$ctx/$deploy-image"
        }
    }

    # 5. Health checks with content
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
$urls = @{ "docker-desktop" = "http://app.stockresearch.local"; "kind-stockresearch" = "http://localhost:30300" }
foreach ($ctx in $Clusters) { Write-Host "Open in Edge ($ctx): $($urls[$ctx])" -ForegroundColor Gray }
