# Deploy NanoGPT to a local Kubernetes cluster (Docker Desktop by default).
#
# Usage (from the project root or anywhere):
#   .\k8s\deploy.ps1                 # build images, apply manifests, restart, wait for rollout, verify
#   .\k8s\deploy.ps1 -SkipBuild      # reuse the existing :k8s images
#   .\k8s\deploy.ps1 -Delete         # remove the nanogpt namespace and everything in it
#   .\k8s\deploy.ps1 -Context <name> # another kubectl context that can use local images
#
# Requires: Docker Desktop with Kubernetes enabled and the ingress-nginx controller.
# Browse via http://app.nanogpt.local etc. after running .\k8s\add-hosts.ps1 once (as Administrator).

param(
    [string]$Context = "docker-desktop",
    [switch]$SkipBuild,
    [switch]$Delete
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$K8sDir = $PSScriptRoot
$ProjectRoot = Split-Path -Parent $K8sDir
$Namespace = "nanogpt"
$Apps = @("nanogpt-api", "nanogpt-dashboard", "torchsharp-inspector", "prometheus", "grafana")

function Invoke-Kubectl {
    & kubectl --context $Context @args
    if ($LASTEXITCODE -ne 0) { throw "kubectl $($args -join ' ') failed (exit $LASTEXITCODE)" }
}

# Apply generated YAML (ConfigMaps / Secret) idempotently
function Set-FromDryRun([string[]]$CreateArgs) {
    $Yaml = & kubectl --context $Context -n $Namespace create @CreateArgs --dry-run=client -o yaml
    if ($LASTEXITCODE -ne 0) { throw "kubectl create $($CreateArgs[0]) failed" }
    $Yaml | & kubectl --context $Context apply -f - | Out-Host
    if ($LASTEXITCODE -ne 0) { throw "kubectl apply for $($CreateArgs[0]) failed" }
}

& kubectl config get-contexts $Context *> $null
if ($LASTEXITCODE -ne 0) { throw "kubectl context '$Context' not found. Enable Kubernetes in Docker Desktop or pass -Context." }

if ($Delete) {
    Write-Host "==> Deleting namespace $Namespace (context $Context)"
    Invoke-Kubectl delete namespace $Namespace --ignore-not-found --wait=true
    Write-Host "Done."
    return
}

if (-not $SkipBuild) {
    Write-Host "==> Building images"
    $Images = @(
        @("nanogpt-api:k8s", $ProjectRoot),
        @("nanogpt-dashboard:k8s", (Join-Path $ProjectRoot "NanoGpt.Dashboard")),
        @("torchsharp-inspector:k8s", (Join-Path $ProjectRoot "TorchSharpInspector"))
    )
    foreach ($Image in $Images) {
        Write-Host "    $($Image[0])"
        docker build -q -t $Image[0] $Image[1] | Out-Null
        if ($LASTEXITCODE -ne 0) { throw "docker build $($Image[0]) failed" }
    }
}

Write-Host "==> Applying manifests (context $Context)"
Invoke-Kubectl apply -f (Join-Path $K8sDir "namespace.yaml")

# Deployments that already exist need a restart to pick up rebuilt :k8s images.
# The namespace exists now, so this query only lists names (empty on a first deploy).
$Existing = @(Invoke-Kubectl -n $Namespace get deployments -o name)

# Monitoring config comes from the same files docker-compose.yml mounts
Set-FromDryRun @("configmap", "prometheus-config", "--from-file=prometheus.yml=$(Join-Path $ProjectRoot 'monitoring\prometheus.yml')")
Set-FromDryRun @("configmap", "grafana-datasources", "--from-file=$(Join-Path $ProjectRoot 'monitoring\grafana\datasources')")

# Grafana admin password: GRAFANA_ADMIN_PASSWORD or the default "admin" (never printed or committed)
$GrafanaPassword = if ($env:GRAFANA_ADMIN_PASSWORD) { $env:GRAFANA_ADMIN_PASSWORD } else { "admin" }
Set-FromDryRun @("secret", "generic", "nanogpt-grafana", "--from-literal=admin-password=$GrafanaPassword")

Invoke-Kubectl apply -k $K8sDir

# Images keep the :k8s tag, so restart existing deployments to pick up a rebuild
# (and new ConfigMap/Secret values). New deployments start with the current images.
if ($Existing.Count -gt 0) {
    Write-Host "==> Restarting existing deployments"
    foreach ($App in $Apps) {
        if ($Existing -contains "deployment.apps/$App") { Invoke-Kubectl -n $Namespace rollout restart deployment/$App | Out-Null }
    }
}

Write-Host "==> Waiting for rollouts"
foreach ($App in $Apps) { Invoke-Kubectl -n $Namespace rollout status deployment/$App --timeout=300s }

Write-Host "==> Verifying through the ingress (http://localhost with Host headers)"
$Checks = @(
    @("app.nanogpt.local", "/health"),
    @("api.nanogpt.local", "/health"),
    @("inspector.nanogpt.local", "/api/health"),
    @("grafana.nanogpt.local", "/api/health"),
    @("prometheus.nanogpt.local", "/-/ready")
)
$Failed = 0
foreach ($Check in $Checks) {
    # Retry for up to ~60 s: ingress-nginx can briefly route to a terminating pod after a rollout
    $Ok = $false
    for ($Attempt = 1; $Attempt -le 12 -and -not $Ok; $Attempt++) {
        try {
            $Response = Invoke-WebRequest -Uri "http://localhost$($Check[1])" -Headers @{ Host = $Check[0] } -UseBasicParsing -TimeoutSec 15
            Write-Host ("    OK   {0}{1} -> {2}" -f $Check[0], $Check[1], $Response.StatusCode)
            $Ok = $true
        } catch {
            $LastError = $_.Exception.Message
            Start-Sleep -Seconds 5
        }
    }
    if (-not $Ok) {
        Write-Host ("    FAIL {0}{1} -> {2}" -f $Check[0], $Check[1], $LastError) -ForegroundColor Red
        $Failed++
    }
}
if ($Failed -gt 0) { throw "$Failed ingress check(s) failed" }

Write-Host ""
Write-Host "NanoGPT is running in namespace '$Namespace':"
Write-Host "  Dashboard   http://app.nanogpt.local"
Write-Host "  API         http://api.nanogpt.local/swagger"
Write-Host "  Inspector   http://inspector.nanogpt.local"
Write-Host "  Grafana     http://grafana.nanogpt.local (admin / GRAFANA_ADMIN_PASSWORD, default admin)"
Write-Host "  Prometheus  http://prometheus.nanogpt.local"
Write-Host "(Hostnames need the hosts-file entries from .\k8s\add-hosts.ps1.)"
