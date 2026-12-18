# Add the NanoGPT ingress hostnames to the Windows hosts file (one-time).
# Run in an elevated (Administrator) PowerShell: .\k8s\add-hosts.ps1

$HostsFile = "C:\Windows\System32\drivers\etc\hosts"
$Names = @("app", "api", "inspector", "grafana", "prometheus") | ForEach-Object { "$_.nanogpt.local" }

$Principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $Principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated (Administrator) PowerShell."
}

$Content = Get-Content $HostsFile -Raw
foreach ($Name in $Names) {
    if ($Content -match "(?m)^\s*127\.0\.0\.1\s+$([regex]::Escape($Name))\s*$") {
        Write-Host "Already present: $Name"
    } else {
        Add-Content $HostsFile "127.0.0.1   $Name"
        Write-Host "Added: 127.0.0.1   $Name"
    }
}
