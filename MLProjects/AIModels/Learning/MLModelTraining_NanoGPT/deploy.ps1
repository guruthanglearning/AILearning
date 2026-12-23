# TorchSharp Inspector Deployment Script (PowerShell)
# This script builds and deploys the TorchSharp Inspector web application

param(
    [switch]$SkipTests,
    [switch]$SkipBuild,
    [switch]$Help
)

# Configuration
$ProjectRoot = $PSScriptRoot
$DockerComposeFile = Join-Path $ProjectRoot "docker-compose.yml"
$BuildConfig = "Release"
$Services = @("nanogpt-api", "nanogpt-dashboard", "torchsharp-inspector", "prometheus", "grafana")
# Host ports for Prometheus/Grafana (same variables and defaults as docker-compose.yml)
$PrometheusPort = if ($env:NANOGPT_PROMETHEUS_PORT) { $env:NANOGPT_PROMETHEUS_PORT } else { "9091" }
$GrafanaPort = if ($env:NANOGPT_GRAFANA_PORT) { $env:NANOGPT_GRAFANA_PORT } else { "3002" }

# Colors for output
$Red = "Red"
$Green = "Green"
$Yellow = "Yellow"
$Blue = "Blue"

# Functions
function Write-Info {
    param([string]$Message)
    Write-Host "[INFO] $Message" -ForegroundColor $Blue
}

function Write-Success {
    param([string]$Message)
    Write-Host "[SUCCESS] $Message" -ForegroundColor $Green
}

function Write-Warning {
    param([string]$Message)
    Write-Host "[WARNING] $Message" -ForegroundColor $Yellow
}

function Write-Error {
    param([string]$Message)
    Write-Host "[ERROR] $Message" -ForegroundColor $Red
}

function Test-Prerequisites {
    Write-Info "Checking prerequisites..."
    
    # Check Docker
    if (-not (Get-Command docker -ErrorAction SilentlyContinue)) {
        Write-Error "Docker is not installed or not in PATH"
        exit 1
    }
    
    # Check Docker Compose
    if (-not ((Get-Command docker-compose -ErrorAction SilentlyContinue) -or 
              (docker compose version 2>$null))) {
        Write-Error "Docker Compose is not installed or not in PATH"
        exit 1
    }
    
    # Check .NET SDK
    if (-not (Get-Command dotnet -ErrorAction SilentlyContinue)) {
        Write-Error ".NET SDK is not installed or not in PATH"
        exit 1
    }
    
    Write-Success "Prerequisites check passed"
}

function Restore-Packages {
    Write-Info "Restoring NuGet packages..."
    Set-Location $ProjectRoot
    # NanoGpt.sln doesn't include the inspector projects, so restore them explicitly
    foreach ($Target in @("NanoGpt.sln", "TorchSharpInspector", "TorchSharpInspector.Tests")) {
        dotnet restore $Target
        if ($LASTEXITCODE -ne 0) {
            Write-Error "Failed to restore NuGet packages for $Target"
            exit 1
        }
    }
    Write-Success "NuGet packages restored"
}

function Build-Applications {
    Write-Info "Building .NET applications..."
    
    # Build TorchSharp Inspector
    Write-Info "Building TorchSharp Inspector..."
    Set-Location (Join-Path $ProjectRoot "TorchSharpInspector")
    dotnet build --configuration $BuildConfig --no-restore
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to build TorchSharp Inspector"
        exit 1
    }
    
    # Build NanoGPT Dashboard
    Write-Info "Building NanoGPT Dashboard..."
    Set-Location (Join-Path $ProjectRoot "NanoGpt.Dashboard")
    dotnet build --configuration $BuildConfig --no-restore
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to build NanoGPT Dashboard"
        exit 1
    }
    
    # Build NanoGPT API
    Write-Info "Building NanoGPT API..."
    Set-Location $ProjectRoot
    dotnet build --configuration $BuildConfig --no-restore
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to build NanoGPT API"
        exit 1
    }
    
    Write-Success "All applications built successfully"
}

function Invoke-Tests {
    Write-Info "Running tests..."
    Set-Location $ProjectRoot
    
    # Run TorchSharp Inspector tests
    $TestProject = Join-Path $ProjectRoot "TorchSharpInspector.Tests"
    if (Test-Path $TestProject) {
        Write-Info "Running TorchSharp Inspector tests..."
        dotnet test $TestProject --configuration $BuildConfig --logger "console;verbosity=minimal"
        if ($LASTEXITCODE -ne 0) {
            Write-Error "Tests failed; not deploying. Fix them, or pass -SkipTests to deploy anyway."
            exit 1
        }
    }
    
    Write-Success "Tests completed"
}

function Build-DockerImages {
    Write-Info "Building Docker images..."
    Set-Location $ProjectRoot
    
    # Build with docker-compose
    if (Get-Command docker-compose -ErrorAction SilentlyContinue) {
        docker-compose -f $DockerComposeFile build --no-cache
    } else {
        docker compose -f $DockerComposeFile build --no-cache
    }
    
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to build Docker images"
        exit 1
    }
    
    Write-Success "Docker images built successfully"
}

function Deploy-Services {
    Write-Info "Deploying services..."
    Set-Location $ProjectRoot
    
    # Stop existing services
    if (Get-Command docker-compose -ErrorAction SilentlyContinue) {
        docker-compose -f $DockerComposeFile down
        docker-compose -f $DockerComposeFile up -d
    } else {
        docker compose -f $DockerComposeFile down
        docker compose -f $DockerComposeFile up -d
    }
    
    if ($LASTEXITCODE -ne 0) {
        Write-Error "Failed to deploy services"
        exit 1
    }
    
    Write-Success "Services deployed successfully"
}

function Wait-ForServices {
    Write-Info "Waiting for services to be healthy..."
    
    $MaxAttempts = 30
    $Attempt = 0
    $AllHealthy = $false
    
    while (($Attempt -lt $MaxAttempts) -and (-not $AllHealthy)) {
        $AllHealthy = $true
        
        foreach ($Service in $Services) {
            try {
                if (Get-Command docker-compose -ErrorAction SilentlyContinue) {
                    $ContainerId = docker-compose -f $DockerComposeFile ps -q $Service 2>$null
                } else {
                    $ContainerId = docker compose -f $DockerComposeFile ps -q $Service 2>$null
                }
                
                # Health status when the service defines a health check, otherwise its run state.
                # A missing container counts as not ready.
                $Status = ""
                if ($ContainerId) {
                    $Status = docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' $ContainerId 2>$null
                }
                if (($Status -ne "healthy") -and ($Status -ne "running")) {
                    $AllHealthy = $false
                    break
                }
            } catch {
                # Service might not have health check
            }
        }
        
        if (-not $AllHealthy) {
            Write-Info "Waiting for services... (attempt $($Attempt + 1)/$MaxAttempts)"
            Start-Sleep 10
            $Attempt++
        }
    }
    
    if ($AllHealthy) {
        Write-Success "All services are healthy"
    } else {
        Write-Error "Services not healthy after $MaxAttempts attempts; check 'docker compose ps' and 'docker compose logs'"
        exit 1
    }
}

# Resolve the Prometheus/Grafana host ports Compose actually published
# (covers overrides from the environment and from a .env file)
function Resolve-Ports {
    foreach ($Entry in @(@("prometheus", "9090", "PrometheusPort"), @("grafana", "3000", "GrafanaPort"))) {
        if (Get-Command docker-compose -ErrorAction SilentlyContinue) {
            $Published = docker-compose -f $DockerComposeFile port $Entry[0] $Entry[1] 2>$null
        } else {
            $Published = docker compose -f $DockerComposeFile port $Entry[0] $Entry[1] 2>$null
        }
        $Published = @($Published) | Where-Object { $_ } | Select-Object -Last 1
        if ($Published) {
            Set-Variable -Name $Entry[2] -Scope Script -Value ($Published -replace '^.*:', '')
        }
    }
}

# One endpoint must answer HTTP 200 with the expected body within the retry window.
# A bare 200 isn't enough (another app on the port can answer any path), so each check
# has one content rule: Exact (trimmed body equals) or
# JsonField + JsonValue (the body is a JSON object whose top-level field equals).
function Test-Endpoint {
    param([hashtable]$Check, [int]$Attempts = 12, [int]$DelaySeconds = 5)

    $last = "no response"
    for ($i = 1; $i -le $Attempts; $i++) {
        try {
            $Response = Invoke-WebRequest -Uri $Check.Url -UseBasicParsing -TimeoutSec 5 -MaximumRedirection 0 -ErrorAction Stop
            $Body = $Response.Content
            if ($Body -is [byte[]]) { $Body = [Text.Encoding]::UTF8.GetString($Body) }
            $Body = [string]$Body
            if ($Response.StatusCode -ne 200) {
                $last = "HTTP $($Response.StatusCode)"
            } elseif ($Check.ContainsKey("Exact") -and -not [string]::Equals($Body.Trim(), $Check.Exact, [StringComparison]::Ordinal)) {
                $last = "body isn't '$($Check.Exact)'"
            } elseif ($Check.ContainsKey("JsonField") -and -not (Test-JsonField $Body $Check.JsonField $Check.JsonValue)) {
                $last = "JSON field '$($Check.JsonField)' isn't '$($Check.JsonValue)'"
            } else {
                return $null
            }
        } catch {
            $last = $_.Exception.Message
        }
        if ($i -lt $Attempts) { Start-Sleep -Seconds $DelaySeconds }
    }
    return $last
}

function Test-JsonField([string]$Body, [string]$Field, [string]$Expected) {
    if (-not $Body.TrimStart().StartsWith('{')) { return $false }
    try { $Json = $Body | ConvertFrom-Json } catch { return $false }
    # Ordinal comparisons: Windows PowerShell's -ceq/-ccontains are linguistic and ignore e.g. NUL
    if (-not @($Json.PSObject.Properties.Name | Where-Object { [string]::Equals($_, $Field, [StringComparison]::Ordinal) })) { return $false }
    return ($Json.$Field -is [string]) -and [string]::Equals($Json.$Field, $Expected, [StringComparison]::Ordinal)
}

# Every service must pass its check, or the deployment fails (exit 1)
function Test-Deployment {
    Write-Info "Verifying deployment..."

    $Checks = @(
        @{ Name = "NanoGPT API";          Url = "http://localhost:8080/health";              Exact = "Healthy" },
        @{ Name = "NanoGPT Dashboard";    Url = "http://localhost:5169/health";              Exact = "Healthy" },
        @{ Name = "TorchSharp Inspector"; Url = "http://localhost:8082/api/health";          Exact = "Healthy" },
        @{ Name = "Grafana";              Url = "http://localhost:$GrafanaPort/api/health";  JsonField = "database"; JsonValue = "ok" },
        @{ Name = "Prometheus";           Url = "http://localhost:$PrometheusPort/-/ready";  Exact = "Prometheus Server is Ready." }
    )

    $Failed = @()
    foreach ($Check in $Checks) {
        $Problem = Test-Endpoint $Check
        if ($null -eq $Problem) {
            Write-Success "$($Check.Name) is healthy ($($Check.Url))"
        } else {
            Write-Error "$($Check.Name) failed its health check ($($Check.Url)): $Problem"
            $Failed += $Check.Name
        }
    }

    if ($Failed.Count -gt 0) {
        Write-Error "Deployment is not healthy: $($Failed -join ', '). Check 'docker compose ps' and 'docker compose logs'."
        exit 1
    }
}

function Show-ServiceUrls {
    Write-Info "Deployment completed! Services are available at:"
    Write-Host ""
    Write-Host "🎭 NanoGPT Dashboard:     http://localhost:5169" -ForegroundColor $Green
    Write-Host "🔍 TorchSharp Inspector:  http://localhost:8082" -ForegroundColor $Blue
    Write-Host "📊 API Documentation:      http://localhost:8080/swagger" -ForegroundColor $Yellow
    Write-Host "📊 Inspector API Docs:     http://localhost:8082/api-docs" -ForegroundColor $Yellow
    Write-Host "📈 Grafana Monitoring:    http://localhost:$GrafanaPort (admin / GRAFANA_ADMIN_PASSWORD on first start, default: admin)" -ForegroundColor $Green
    Write-Host "📊 Prometheus Metrics:     http://localhost:$PrometheusPort" -ForegroundColor $Blue
    Write-Host ""
    Write-Host "Health Checks:" -ForegroundColor $Yellow
    Write-Host "  • API Health:       http://localhost:8080/health"
    Write-Host "  • Inspector Health: http://localhost:8082/api/health"
    Write-Host ""
}

function Show-Help {
    Write-Host "TorchSharp Inspector Deployment Script"
    Write-Host "Usage: .\deploy.ps1 [options]"
    Write-Host ""
    Write-Host "Options:"
    Write-Host "  -SkipTests   Skip running tests"
    Write-Host "  -SkipBuild   Skip building applications"
    Write-Host "  -Help        Show this help message"
    Write-Host ""
}

# Main deployment process
function Main {
    if ($Help) {
        Show-Help
        return
    }
    
    Write-Info "TorchSharp Inspector Deployment Script v1.0.0"
    Write-Info "================================================"
    
    # Execute deployment steps
    Test-Prerequisites
    
    if (-not $SkipBuild) {
        Restore-Packages
        Build-Applications
        
        if (-not $SkipTests) {
            Invoke-Tests
        }
    }
    
    Build-DockerImages
    Deploy-Services
    Wait-ForServices
    Resolve-Ports
    Test-Deployment
    Show-ServiceUrls
    
    Write-Success "🎉 Deployment completed successfully!"
}

# Execute main function, unless the script is dot-sourced (the health-check tests in
# tests/deploy load its functions that way)
if ($MyInvocation.InvocationName -ne '.') { Main }