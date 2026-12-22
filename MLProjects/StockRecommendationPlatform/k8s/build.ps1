# Build Docker images for Kubernetes deployment.
# Run from the StockRecommendationPlatform directory.
# Usage: .\k8s\build.ps1

Set-StrictMode -Version Latest
$ErrorActionPreference = "Stop"

$ProjectRoot = Split-Path -Parent $PSScriptRoot

function Assert-Built([string]$Image) {
    if ($LASTEXITCODE -ne 0) {
        Write-Host "docker build failed for $Image (exit code $LASTEXITCODE). No deployment should use the old image." -ForegroundColor Red
        exit $LASTEXITCODE
    }
}

Write-Host "==> Building backend image: stockresearch-backend:latest"
docker build -t stockresearch-backend:latest "$ProjectRoot"
Assert-Built "stockresearch-backend:latest"

Write-Host "==> Building frontend image: stockresearch-frontend:k8s (NEXT_PUBLIC_API_URL=http://api.stockresearch.local)"
docker build `
  --build-arg NEXT_PUBLIC_API_URL=http://api.stockresearch.local `
  -t stockresearch-frontend:k8s `
  "$ProjectRoot\frontend"
Assert-Built "stockresearch-frontend:k8s"

Write-Host ""
Write-Host "Images built:"
docker images --filter "reference=stockresearch-*" --format "table {{.Repository}}:{{.Tag}}\t{{.Size}}\t{{.CreatedAt}}"
