<#
.SYNOPSIS
    Deploy the Multi-Agent Dev Team (API + UI) to a local Kubernetes cluster (Docker Desktop).

.PARAMETER ApiKey
    Anthropic API key. Optional: if omitted, the key comes from the ANTHROPIC_API_KEY
    environment variable, then src/MultiAgentDevTeam.Orchestrator/appsettings.secrets.json,
    then a masked prompt (see scripts/Resolve-AnthropicApiKey.ps1). Passing it here saves
    it in your shell history, so prefer the other sources.
    If no key is found but the cluster already has the agent-secrets Secret, it is reused.

.PARAMETER Down
    Remove all Kubernetes resources (delete the namespace).

.PARAMETER SkipBuild
    Skip rebuilding Docker images (use existing images).

.EXAMPLE
    .\deploy-k8s.ps1
    .\deploy-k8s.ps1 -SkipBuild
    .\deploy-k8s.ps1 -Down
#>

param(
    [string]$ApiKey,
    [switch]$Down,
    [switch]$SkipBuild
)

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"
. (Join-Path $PSScriptRoot "Resolve-AnthropicApiKey.ps1")
. (Join-Path $PSScriptRoot "Assert-Healthy.ps1")

$Root      = Split-Path -Parent $PSScriptRoot
$K8sDir    = Join-Path $Root "k8s"
$DockerDir = Join-Path $Root "docker"
$Namespace = "multi-agent-dev-team"

Write-Host "================================================" -ForegroundColor Cyan
Write-Host "  Multi-Agent Dev Team - Kubernetes Deployment" -ForegroundColor Cyan
Write-Host "================================================" -ForegroundColor Cyan

# The images are built locally with imagePullPolicy: Never, so they exist only in
# Docker Desktop's cluster. Refuse any other current context (e.g. kind), before
# anything runs, -Down included. Every kubectl call below also pins the context, so
# switching contexts mid-run (say, during the image builds) can't redirect it.
$Context = "docker-desktop"
$current = (& { $ErrorActionPreference = 'Continue'; kubectl config current-context 2>$null })
if ($current -cne $Context) {
    Write-Error "Current kubectl context is '$current', not '$Context'. Run: kubectl config use-context $Context"
    exit 1
}
Write-Host "Context: $Context" -ForegroundColor Green

# kubectl pinned to docker-desktop; any non-zero exit stops the deployment
function Invoke-Kubectl {
    & kubectl --context $Context @args
    if ($LASTEXITCODE -ne 0) { throw "kubectl $($args -join ' ') failed (exit code $LASTEXITCODE)." }
}

# Tear down
if ($Down) {
    Write-Host "`nRemoving Kubernetes namespace '$Namespace'..." -ForegroundColor Yellow
    Invoke-Kubectl delete namespace $Namespace --ignore-not-found
    Write-Host "Namespace removed." -ForegroundColor Green
    exit 0
}

# Validate prerequisites
Write-Host "`n[0/8] Validating prerequisites..." -ForegroundColor Yellow

& { $ErrorActionPreference = 'Continue'; kubectl --context $Context cluster-info 2>&1 | Out-Null }
if ($LASTEXITCODE -ne 0) {
    Write-Error "kubectl cannot reach a cluster. Ensure Docker Desktop Kubernetes is enabled."
    exit 1
}
Write-Host "Kubernetes cluster reachable." -ForegroundColor Green


# Resolve the API key before building anything, so a missing key fails fast
$resolvedKey = Resolve-AnthropicApiKey -ApiKey $ApiKey -AllowMissing
if (-not $resolvedKey) {
    # Stderr from a native command is a terminating error under "Stop" in Windows PowerShell
    $secretExists = & { $ErrorActionPreference = 'Continue'; kubectl --context $Context get secret agent-secrets -n $Namespace -o name 2>$null; $LASTEXITCODE -eq 0 }
    if (-not ($secretExists | Select-Object -Last 1)) {
        # Nothing to reuse either; let the resolver raise its full "how to provide a key" error
        $null = Resolve-AnthropicApiKey -NonInteractive
    }
    Write-Warning "No API key found; reusing the existing 'agent-secrets' Secret in the cluster."
}

# Step 1: Build Orchestrator image
if (-not $SkipBuild) {
    Write-Host "`n[1/8] Building Orchestrator Docker image..." -ForegroundColor Yellow
    docker build -f "$DockerDir\Dockerfile" -t multi-agent-dev-team:latest $Root
    if ($LASTEXITCODE -ne 0) { Write-Error "Orchestrator Docker build failed."; exit 1 }
    Write-Host "Orchestrator image built." -ForegroundColor Green
} else {
    Write-Host "`n[1/8] Skipping Orchestrator image build (-SkipBuild)" -ForegroundColor DarkYellow
}

# Step 2: Build UI image
if (-not $SkipBuild) {
    Write-Host "`n[2/8] Building UI Docker image..." -ForegroundColor Yellow
    docker build -f "$DockerDir\Dockerfile.ui" -t multi-agent-dev-team-ui:latest $Root
    if ($LASTEXITCODE -ne 0) { Write-Error "UI Docker build failed."; exit 1 }
    Write-Host "UI image built." -ForegroundColor Green
} else {
    Write-Host "`n[2/8] Skipping UI image build (-SkipBuild)" -ForegroundColor DarkYellow
}

# Step 3: Namespace
Write-Host "`n[3/8] Creating namespace..." -ForegroundColor Yellow
Invoke-Kubectl apply -f "$K8sDir\namespace.yaml"

# Step 4: Secret
if ($resolvedKey) {
    Write-Host "`n[4/8] Applying secret..." -ForegroundColor Yellow
    Set-KubernetesApiKeySecret -Key $resolvedKey -Namespace $Namespace -Context $Context
    Write-Host "Secret applied." -ForegroundColor Green
} else {
    Write-Host "`n[4/8] Keeping existing secret" -ForegroundColor DarkYellow
}

# Step 5: ConfigMap
Write-Host "`n[5/8] Applying ConfigMap..." -ForegroundColor Yellow
Invoke-Kubectl apply -f "$K8sDir\configmap.yaml"
Invoke-Kubectl apply -f "$K8sDir\pvc.yaml"

# Step 6: Orchestrator Deployment + Service
Write-Host "`n[6/8] Applying Orchestrator Deployment and Service..." -ForegroundColor Yellow
Invoke-Kubectl apply -f "$K8sDir\deployment.yaml"
Invoke-Kubectl apply -f "$K8sDir\service.yaml"

# Step 7: UI Deployment + Service
Write-Host "`n[7/8] Applying UI Deployment, Service and Ingress..." -ForegroundColor Yellow
Invoke-Kubectl apply -f "$K8sDir\deployment-ui.yaml"
Invoke-Kubectl apply -f "$K8sDir\service-ui.yaml"
# app./api.multiagentdevteam.local through ingress-nginx; needs the hosts-file entries in k8s/ingress.yaml
Invoke-Kubectl apply -f "$K8sDir\ingress.yaml"

# Step 8: Restart pods and wait for readiness. Pods read the Secret and the :latest image
# only at startup, so without a restart a rotated key or rebuilt image is never picked up.
Write-Host "`n[8/8] Restarting pods and waiting for them to be ready..." -ForegroundColor Yellow
Invoke-Kubectl rollout restart deployment/orchestrator deployment/ui -n $Namespace
kubectl --context $Context rollout status deployment/orchestrator -n $Namespace --timeout=120s
if ($LASTEXITCODE -ne 0) {
    Write-Error "Orchestrator rollout timed out. Check: kubectl get pods -n $Namespace"
    exit 1
} else {
    Write-Host "  Orchestrator pod is ready!" -ForegroundColor Green
}

kubectl --context $Context rollout status deployment/ui -n $Namespace --timeout=60s
if ($LASTEXITCODE -ne 0) {
    Write-Error "UI rollout timed out. Check: kubectl get pods -n $Namespace"
    exit 1
} else {
    Write-Host "  UI pod is ready!" -ForegroundColor Green
}

# Verify through the ingress with Host headers (works without hosts-file entries).
# Ingress-nginx can briefly route to a terminating pod right after a rollout, hence the retries.
Write-Host "`nVerifying through the ingress..." -ForegroundColor Yellow
try {
    Assert-Healthy -Checks @(
        @{ Name = "Orchestrator API"; Url = "http://localhost/health"; HostHeader = "api.multiagentdevteam.local"; Contains = '"status":"healthy"' },
        @{ Name = "UI";               Url = "http://localhost/";       HostHeader = "app.multiagentdevteam.local"; Contains = "<title>MultiAgent Dev Team</title>" }
    )
} catch {
    Write-Host $_.Exception.Message -ForegroundColor Red
    Write-Host "  Check: kubectl get pods,ingress -n $Namespace" -ForegroundColor Gray
    exit 1
}

# Summary
Write-Host "`n================================================" -ForegroundColor Green
Write-Host "  Deployment complete!" -ForegroundColor Green
Write-Host "================================================" -ForegroundColor Green
Write-Host "  UI          : http://app.multiagentdevteam.local  (or http://localhost:30000)" -ForegroundColor Cyan
Write-Host "  API (Swagger): http://api.multiagentdevteam.local  (or http://localhost:30080)" -ForegroundColor Cyan
Write-Host "  Health      : http://api.multiagentdevteam.local/health" -ForegroundColor Cyan
Write-Host "  The hostnames need hosts-file entries; see k8s/ingress.yaml" -ForegroundColor Gray
Write-Host "`nUseful commands:" -ForegroundColor Gray
Write-Host "  kubectl get pods -n $Namespace" -ForegroundColor Gray
Write-Host "  kubectl logs -f deployment/orchestrator -n $Namespace" -ForegroundColor Gray
Write-Host "  kubectl logs -f deployment/ui -n $Namespace" -ForegroundColor Gray
Write-Host "  kubectl scale deployment/orchestrator --replicas=2 -n $Namespace" -ForegroundColor Gray
Write-Host "  .\deploy-k8s.ps1 -Down   # tear everything down" -ForegroundColor Gray
