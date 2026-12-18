# Add the NanoGPT ingress hostnames to the Windows hosts file (one-time).
# Run in an elevated (Administrator) PowerShell: .\k8s\add-hosts.ps1

$HostsFile = "C:\Windows\System32\drivers\etc\hosts"
$Names = @("app", "api", "inspector", "grafana", "prometheus") | ForEach-Object { "$_.nanogpt.local" }

$Principal = New-Object Security.Principal.WindowsPrincipal([Security.Principal.WindowsIdentity]::GetCurrent())
if (-not $Principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    throw "Run this script from an elevated (Administrator) PowerShell."
}

$Content = Get-Content $HostsFile -Raw
$Missing = @()
foreach ($Name in $Names) {
    if ($Content -match "(?m)^\s*127\.0\.0\.1\s+$([regex]::Escape($Name))\s*$") {
        Write-Host "Already present: $Name"
    } else {
        $Missing += "127.0.0.1   $Name"
    }
}
if ($Missing.Count -eq 0) { return }

# Write all missing entries at once, retrying: Windows (e.g. the DNS Client service or
# antivirus) can hold the hosts file briefly, which makes a single write fail.
$Prefix = if ($Content -and -not $Content.EndsWith("`n")) { "`r`n" } else { "" }
$Text = $Prefix + (($Missing -join "`r`n") + "`r`n")
for ($Attempt = 1; $Attempt -le 10; $Attempt++) {
    try {
        [System.IO.File]::AppendAllText($HostsFile, $Text)
        $Missing | ForEach-Object { Write-Host "Added: $_" }
        return
    } catch {
        if ($Attempt -eq 10) { throw "Could not write $HostsFile after 10 attempts: $($_.Exception.Message)" }
        Start-Sleep -Milliseconds 500
    }
}
