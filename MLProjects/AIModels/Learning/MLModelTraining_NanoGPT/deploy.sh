#!/bin/bash

# TorchSharp Inspector Deployment Script
# This script builds and deploys the TorchSharp Inspector web application

set -e  # Exit on any error

echo "🚀 Starting TorchSharp Inspector Deployment..."

# Configuration
PROJECT_ROOT="$(cd "$(dirname "${BASH_SOURCE[0]}")" && pwd)"
DOCKER_COMPOSE_FILE="$PROJECT_ROOT/docker-compose.yml"
BUILD_CONFIG="Release"
SERVICES=("nanogpt-api" "nanogpt-dashboard" "torchsharp-inspector" "prometheus" "grafana")
# Host ports for Prometheus/Grafana (same variables and defaults as docker-compose.yml)
PROMETHEUS_PORT="${NANOGPT_PROMETHEUS_PORT:-9091}"
GRAFANA_PORT="${NANOGPT_GRAFANA_PORT:-3002}"

# Colors for output
RED='\033[0;31m'
GREEN='\033[0;32m'
YELLOW='\033[1;33m'
BLUE='\033[0;34m'
NC='\033[0m' # No Color

# Functions
log_info() {
    echo -e "${BLUE}[INFO]${NC} $1"
}

log_success() {
    echo -e "${GREEN}[SUCCESS]${NC} $1"
}

log_warning() {
    echo -e "${YELLOW}[WARNING]${NC} $1"
}

log_error() {
    echo -e "${RED}[ERROR]${NC} $1"
}

# Check prerequisites
check_prerequisites() {
    log_info "Checking prerequisites..."
    
    # Check Docker
    if ! command -v docker &> /dev/null; then
        log_error "Docker is not installed or not in PATH"
        exit 1
    fi
    
    # Check Docker Compose
    if ! command -v docker-compose &> /dev/null && ! docker compose version &> /dev/null; then
        log_error "Docker Compose is not installed or not in PATH"
        exit 1
    fi
    
    # Check .NET SDK
    if ! command -v dotnet &> /dev/null; then
        log_error ".NET SDK is not installed or not in PATH"
        exit 1
    fi
    
    log_success "Prerequisites check passed"
}

# Build .NET applications
build_applications() {
    log_info "Building .NET applications..."
    
    # Build TorchSharp Inspector
    log_info "Building TorchSharp Inspector..."
    cd "$PROJECT_ROOT/TorchSharpInspector"
    dotnet build --configuration $BUILD_CONFIG --no-restore
    # Inspector tests run in run_tests (skipped with --skip-tests)
    
    # Build NanoGPT Dashboard
    log_info "Building NanoGPT Dashboard..."
    cd "$PROJECT_ROOT/NanoGpt.Dashboard"
    dotnet build --configuration $BUILD_CONFIG --no-restore
    
    # Build NanoGPT API
    log_info "Building NanoGPT API..."
    cd "$PROJECT_ROOT"
    dotnet build --configuration $BUILD_CONFIG --no-restore
    
    log_success "All applications built successfully"
}

# Restore NuGet packages
restore_packages() {
    log_info "Restoring NuGet packages..."
    cd "$PROJECT_ROOT"
    # NanoGpt.sln doesn't include the inspector projects, so restore them explicitly
    dotnet restore NanoGpt.sln
    dotnet restore TorchSharpInspector
    dotnet restore TorchSharpInspector.Tests
    log_success "NuGet packages restored"
}

# Run tests
run_tests() {
    log_info "Running tests..."
    cd "$PROJECT_ROOT"
    
    # Run TorchSharp Inspector tests
    if [ -d "TorchSharpInspector.Tests" ]; then
        log_info "Running TorchSharp Inspector tests..."
        if ! dotnet test TorchSharpInspector.Tests --configuration $BUILD_CONFIG --logger "console;verbosity=minimal"; then
            log_error "Tests failed; not deploying. Fix them, or pass --skip-tests to deploy anyway."
            exit 1
        fi
    fi
    
    log_success "Tests completed"
}

# Build Docker images
build_docker_images() {
    log_info "Building Docker images..."
    cd "$PROJECT_ROOT"
    
    # Build with docker-compose
    if command -v docker-compose &> /dev/null; then
        docker-compose -f "$DOCKER_COMPOSE_FILE" build --no-cache
    else
        docker compose -f "$DOCKER_COMPOSE_FILE" build --no-cache
    fi
    
    log_success "Docker images built successfully"
}

# Deploy services
deploy_services() {
    log_info "Deploying services..."
    cd "$PROJECT_ROOT"
    
    # Stop existing services
    if command -v docker-compose &> /dev/null; then
        docker-compose -f "$DOCKER_COMPOSE_FILE" down
        docker-compose -f "$DOCKER_COMPOSE_FILE" up -d
    else
        docker compose -f "$DOCKER_COMPOSE_FILE" down
        docker compose -f "$DOCKER_COMPOSE_FILE" up -d
    fi
    
    log_success "Services deployed successfully"
}

# Wait for services to be healthy
wait_for_services() {
    log_info "Waiting for services to be healthy..."
    
    local max_attempts=30
    local attempt=0
    local all_healthy=false
    
    while [ $attempt -lt $max_attempts ] && [ "$all_healthy" = false ]; do
        all_healthy=true
        
        for service in "${SERVICES[@]}"; do
            if command -v docker-compose &> /dev/null; then
                cid=$(docker-compose -f "$DOCKER_COMPOSE_FILE" ps -q "$service")
            else
                cid=$(docker compose -f "$DOCKER_COMPOSE_FILE" ps -q "$service")
            fi
            # Health status when the service defines a health check, otherwise its run state
            status=""
            if [ -n "$cid" ]; then
                status=$(docker inspect -f '{{if .State.Health}}{{.State.Health.Status}}{{else}}{{.State.Status}}{{end}}' "$cid" 2>/dev/null || true)
            fi
            # healthy = health check passing; running = no health check (prometheus, grafana)
            if [ "$status" != "healthy" ] && [ "$status" != "running" ]; then
                all_healthy=false
                break
            fi
        done
        
        if [ "$all_healthy" = false ]; then
            log_info "Waiting for services... (attempt $((attempt + 1))/$max_attempts)"
            sleep 10
            attempt=$((attempt + 1))  # ((attempt++)) returns status 1 when attempt is 0, which set -e treats as a failure
        fi
    done
    
    if [ "$all_healthy" = true ]; then
        log_success "All services are healthy"
    else
        log_error "Services not healthy after $max_attempts attempts; check 'docker compose ps' and 'docker compose logs'"
        exit 1
    fi
}

# Resolve the Prometheus/Grafana host ports Compose actually published
# (covers overrides from the environment and from a .env file)
resolve_ports() {
    local p
    if command -v docker-compose &> /dev/null; then
        p=$(docker-compose -f "$DOCKER_COMPOSE_FILE" port prometheus 9090 2>/dev/null | tail -n 1)
        [ -n "$p" ] && PROMETHEUS_PORT="${p##*:}"
        p=$(docker-compose -f "$DOCKER_COMPOSE_FILE" port grafana 3000 2>/dev/null | tail -n 1)
        [ -n "$p" ] && GRAFANA_PORT="${p##*:}"
    else
        p=$(docker compose -f "$DOCKER_COMPOSE_FILE" port prometheus 9090 2>/dev/null | tail -n 1)
        [ -n "$p" ] && PROMETHEUS_PORT="${p##*:}"
        p=$(docker compose -f "$DOCKER_COMPOSE_FILE" port grafana 3000 2>/dev/null | tail -n 1)
        [ -n "$p" ] && GRAFANA_PORT="${p##*:}"
    fi
    return 0
}

# One endpoint must answer HTTP 200 with the expected body within ~1 minute.
# A bare 200 isn't enough (another app on the port can answer any path), so each check
# has a rule: exact (trimmed body equals), contains (body includes) or json_ok (a JSON
# object whose top-level "database" is "ok", for Grafana's /api/health).
check_endpoint() {
    local name=$1 url=$2 rule=$3 expected=$4 body="" attempt
    for attempt in $(seq 1 12); do
        if body=$(curl -fsS --max-time 5 "$url" 2>&1); then
            case "$rule" in
                exact)    [ "$(printf '%s' "$body" | tr -d '[:space:]')" = "$expected" ] && { log_success "$name is healthy ($url)"; return 0; } ;;
                contains) case "$body" in *"$expected"*) log_success "$name is healthy ($url)"; return 0 ;; esac ;;
                json_ok)  printf '%s' "$body" | grep -qE '^[[:space:]]*\{' && printf '%s' "$body" | grep -qE '"database"[[:space:]]*:[[:space:]]*"ok"' && { log_success "$name is healthy ($url)"; return 0; } ;;
            esac
        fi
        [ "$attempt" -lt 12 ] && sleep 5
    done
    log_error "$name failed its health check ($url): last response: ${body:0:120}"
    return 1
}

# Verify deployment: every service must pass, or the deployment fails (exit 1)
verify_deployment() {
    log_info "Verifying deployment..."
    local failed=0
    check_endpoint "NanoGPT API"          "http://localhost:8080/health"                exact    "Healthy" || failed=1
    check_endpoint "NanoGPT Dashboard"    "http://localhost:5169/health"                exact    "Healthy" || failed=1
    check_endpoint "TorchSharp Inspector" "http://localhost:8082/api/health"            exact    "Healthy" || failed=1
    check_endpoint "Grafana"              "http://localhost:$GRAFANA_PORT/api/health"   json_ok  ""        || failed=1
    check_endpoint "Prometheus"           "http://localhost:$PROMETHEUS_PORT/-/ready"   contains "Ready"   || failed=1
    if [ "$failed" -ne 0 ]; then
        log_error "Deployment is not healthy. Check 'docker compose ps' and 'docker compose logs'."
        exit 1
    fi
}

# Display service URLs
display_urls() {
    log_info "Deployment completed! Services are available at:"
    echo ""
    echo -e "${GREEN}🎭 NanoGPT Dashboard:${NC}     http://localhost:5169"
    echo -e "${BLUE}🔍 TorchSharp Inspector:${NC}  http://localhost:8082"
    echo -e "${YELLOW}📊 API Documentation:${NC}      http://localhost:8080/swagger"
    echo -e "${YELLOW}📊 Inspector API Docs:${NC}     http://localhost:8082/api-docs"
    echo -e "${GREEN}📈 Grafana Monitoring:${NC}    http://localhost:$GRAFANA_PORT (admin / GRAFANA_ADMIN_PASSWORD on first start, default: admin)"
    echo -e "${BLUE}📊 Prometheus Metrics:${NC}     http://localhost:$PROMETHEUS_PORT"
    echo ""
    echo -e "${YELLOW}Health Checks:${NC}"
    echo -e "  • API Health:       http://localhost:8080/health"
    echo -e "  • Inspector Health: http://localhost:8082/api/health"
    echo ""
}

# Main deployment process
main() {
    log_info "TorchSharp Inspector Deployment Script v1.0.0"
    log_info "================================================"
    
    # Parse command line arguments
    SKIP_TESTS=false
    SKIP_BUILD=false
    
    while [[ $# -gt 0 ]]; do
        case $1 in
            --skip-tests)
                SKIP_TESTS=true
                shift
                ;;
            --skip-build)
                SKIP_BUILD=true
                shift
                ;;
            --help)
                echo "Usage: $0 [options]"
                echo ""
                echo "Options:"
                echo "  --skip-tests   Skip running tests"
                echo "  --skip-build   Skip building applications"
                echo "  --help         Show this help message"
                exit 0
                ;;
            *)
                log_error "Unknown option: $1"
                exit 1
                ;;
        esac
    done
    
    # Execute deployment steps
    check_prerequisites
    
    if [ "$SKIP_BUILD" = false ]; then
        restore_packages
        build_applications
        
        if [ "$SKIP_TESTS" = false ]; then
            run_tests
        fi
    fi
    
    build_docker_images
    deploy_services
    wait_for_services
    resolve_ports
    verify_deployment
    display_urls
    
    log_success "🎉 Deployment completed successfully!"
}

# Execute main function
main "$@"