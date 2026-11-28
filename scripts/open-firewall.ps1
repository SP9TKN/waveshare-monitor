# Lets the Waveshare panel reach the server through Windows Firewall: TCP 7798 (control),
# UDP 7797 (discovery) and UDP 7799 (pixels), scoped to this program and to the local network.
# The CYD Monitor's own rules ("CYD Monitor ...") are not touched. Needs administrator rights;
# the .cmd wrapper asks for them.

. "$PSScriptRoot\ws-common.ps1"

$name = 'WS Monitor Serwer'
Get-NetFirewallRule -DisplayName "$name*" -ErrorAction SilentlyContinue | Remove-NetFirewallRule

foreach ($proto in 'TCP', 'UDP') {
    New-NetFirewallRule -DisplayName "$name ($proto)" -Direction Inbound -Action Allow `
        -Program $wsExe -Protocol $proto -RemoteAddress LocalSubnet -Profile Any | Out-Null
}
Write-Host "Zapora: dodano reguly '$name' dla $wsExe (tylko siec lokalna)." -ForegroundColor Green
