param([string]$PeerAddress, [string]$ProgramPath)
$ErrorActionPreference = 'Stop'
if (!$ProgramPath) {
    $settings = 'HKCU:\Software\MyMouseShare'
    $saved = (Get-ItemProperty -LiteralPath $settings -Name InstallDirectory -ErrorAction SilentlyContinue).InstallDirectory
    if ($saved -and (Test-Path -LiteralPath (Join-Path $saved 'MyMouseShare.exe') -PathType Leaf)) {
        $ProgramPath = Join-Path $saved 'MyMouseShare.exe'
    } else {
        $ProgramPath = Join-Path $env:LOCALAPPDATA 'Programs\MyMouseShare\MyMouseShare.exe'
        if (!(Test-Path -LiteralPath $ProgramPath -PathType Leaf)) {
            $ProgramPath = Join-Path $env:LOCALAPPDATA 'MyMouseShare\MyMouseShare.exe'
        }
    }
}
if (!(Test-Path -LiteralPath $ProgramPath)) { throw 'Install MyMouseShare on the receiving PC first.' }

if (!$PeerAddress) { $PeerAddress = Read-Host 'Enter the IPv4 address of the PC with the keyboard and mouse' }
$peer = $null
if ($PeerAddress -notmatch '^\d{1,3}(\.\d{1,3}){3}$' -or
    ![Net.IPAddress]::TryParse($PeerAddress, [ref]$peer) -or
    $peer.AddressFamily -ne [Net.Sockets.AddressFamily]::InterNetwork -or
    $peer.Equals([Net.IPAddress]::Any) -or [Net.IPAddress]::IsLoopback($peer) -or
    $peer.GetAddressBytes()[0] -ge 224) {
    throw 'Enter one valid IPv4 address for the trusted PC.'
}
$PeerAddress = $peer.ToString()
$identity = [Security.Principal.WindowsIdentity]::GetCurrent()
$principal = New-Object Security.Principal.WindowsPrincipal($identity)
if (!$principal.IsInRole([Security.Principal.WindowsBuiltInRole]::Administrator)) {
    $parameters = @('-NoProfile', '-ExecutionPolicy', 'Bypass', '-File', ('"{0}"' -f $PSCommandPath),
        '-PeerAddress', $PeerAddress, '-ProgramPath', ('"{0}"' -f $ProgramPath))
    $elevated = Start-Process powershell.exe -Verb RunAs -ArgumentList $parameters -Wait -PassThru
    if ($elevated.ExitCode -ne 0) { throw 'Windows could not create the firewall rule.' }
    exit
}

$rule = @{
    DisplayName = 'MyMouseShare receiver from ' + $PeerAddress
    Direction = 'Inbound'
    Action = 'Allow'
    Profile = 'Any'
    Protocol = 'TCP'
    LocalPort = 49174
    RemoteAddress = $PeerAddress
    Program = $ProgramPath
}
$name = 'MyMouseShare.Peer.' + $PeerAddress + '.' + [IO.Path]::GetFileName((Split-Path $ProgramPath -Parent))
$existing = Get-NetFirewallRule -Name $name -ErrorAction SilentlyContinue
if ($existing) { Set-NetFirewallRule -Name $name @rule | Out-Null }
else { New-NetFirewallRule -Name $name @rule | Out-Null }

