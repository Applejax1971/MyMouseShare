param([string]$InstallDirectory)
$ErrorActionPreference = 'Stop'

$source = Join-Path $PSScriptRoot 'MyMouseShare.exe'
if (!(Test-Path -LiteralPath $source -PathType Leaf)) {
    throw 'Extract the whole MyMouseShare ZIP before running the installer.'
}

$settings = 'HKCU:\Software\MyMouseShare'
$defaultFolder = Join-Path $env:LOCALAPPDATA 'Programs\MyMouseShare'
$legacyFolder = Join-Path $env:LOCALAPPDATA 'MyMouseShare'
$saved = (Get-ItemProperty -LiteralPath $settings -Name InstallDirectory -ErrorAction SilentlyContinue).InstallDirectory
$suggested = $defaultFolder
if ($saved -and (Test-Path -LiteralPath (Join-Path $saved 'MyMouseShare.exe') -PathType Leaf)) {
    $suggested = $saved
} elseif (Test-Path -LiteralPath (Join-Path $legacyFolder 'MyMouseShare.exe') -PathType Leaf) {
    $suggested = $legacyFolder
}

function Select-InstallDirectory([string]$suggestion) {
    Add-Type -AssemblyName System.Windows.Forms, System.Drawing
    [Windows.Forms.Application]::EnableVisualStyles()

    $form = New-Object Windows.Forms.Form
    $form.Text = 'Install MyMouseShare'
    $form.StartPosition = 'CenterScreen'
    $form.FormBorderStyle = 'FixedDialog'
    $form.MaximizeBox = $false
    $form.MinimizeBox = $false
    $form.ClientSize = [Drawing.Size]::new(526, 141)
    $form.Font = [Drawing.Font]::new('Segoe UI', 9)
    $label = New-Object Windows.Forms.Label
    $label.Text = 'Choose the folder where MyMouseShare will be installed.'
    $label.Location = [Drawing.Point]::new(14, 15)
    $label.AutoSize = $true

    $pathBox = New-Object Windows.Forms.TextBox
    $pathBox.SetBounds(14, 44, 400, 24)
    $pathBox.Text = $suggestion
    $pathBox.Add_TextChanged({ $install.Enabled = ![string]::IsNullOrWhiteSpace($pathBox.Text) })

    $browse = New-Object Windows.Forms.Button
    $browse.Text = 'Browse...'
    $browse.SetBounds(424, 42, 87, 27)
    $browse.Add_Click({
        $picker = New-Object Windows.Forms.FolderBrowserDialog
        try {
            $picker.Description = 'Choose or create the folder for MyMouseShare.'
            $picker.ShowNewFolderButton = $true
            $initial = [Environment]::ExpandEnvironmentVariables($pathBox.Text.Trim().Trim('"'))
            if (Test-Path -LiteralPath $initial -PathType Container) {
                $picker.SelectedPath = $initial
            } else {
                $picker.SelectedPath = $env:LOCALAPPDATA
            }
            if ($picker.ShowDialog($form) -eq [Windows.Forms.DialogResult]::OK) {
                $pathBox.Text = $picker.SelectedPath
            }
        } finally { $picker.Dispose() }
    })

    $install = New-Object Windows.Forms.Button
    $install.Text = 'Install'
    $install.DialogResult = [Windows.Forms.DialogResult]::OK
    $install.SetBounds(334, 96, 83, 28)
    $cancel = New-Object Windows.Forms.Button
    $cancel.Text = 'Cancel'
    $cancel.DialogResult = [Windows.Forms.DialogResult]::Cancel
    $cancel.SetBounds(428, 96, 83, 28)
    $form.AcceptButton = $install
    $form.CancelButton = $cancel
    $form.Controls.AddRange(@($label, $pathBox, $browse, $install, $cancel))
    try {
        if ($form.ShowDialog() -eq [Windows.Forms.DialogResult]::OK) { $pathBox.Text }
    } finally { $form.Dispose() }
}

if (!$InstallDirectory) { $InstallDirectory = Select-InstallDirectory $suggested }
if (!$InstallDirectory) { return }
$chosen = [Environment]::ExpandEnvironmentVariables($InstallDirectory.Trim().Trim('"'))
if ($chosen -notmatch '^(?:[a-zA-Z]:[\\/]|\\\\[^\\]+\\[^\\]+)') {
    throw 'Choose a full folder path, such as C:\Apps\MyMouseShare.'
}
$installFolder = [IO.Path]::GetFullPath($chosen).TrimEnd('\')
if ($installFolder -eq [IO.Path]::GetPathRoot([IO.Path]::GetFullPath($chosen)).TrimEnd('\')) {
    throw 'Choose a dedicated folder for MyMouseShare inside the drive.'
}
$extracted = [IO.Path]::GetFullPath($PSScriptRoot).TrimEnd('\')
if ($installFolder.Equals($extracted, [StringComparison]::OrdinalIgnoreCase) -or
    $installFolder.StartsWith($extracted + '\', [StringComparison]::OrdinalIgnoreCase)) {
    throw 'Choose an install folder outside the extracted download so you can delete the download afterward.'
}

$sessionId = (Get-Process -Id $PID).SessionId
$running = Get-Process MyMouseShare -ErrorAction SilentlyContinue | Where-Object SessionId -eq $sessionId
if ($running) {
    throw 'Exit MyMouseShare from its mouse icon in the notification area, then rerun this installer. In version 3.0 and earlier, close the window.'
}

$target = Join-Path $installFolder 'MyMouseShare.exe'
[IO.Directory]::CreateDirectory($installFolder) | Out-Null
Set-Location -LiteralPath $installFolder
$subject = "CN=MyMouseShare $env:COMPUTERNAME"
$store = New-Object System.Security.Cryptography.X509Certificates.X509Store('My', 'CurrentUser')
try {
    $store.Open('ReadOnly')
    $certificate = $store.Certificates |
        Where-Object { $_.Subject -eq $subject -and $_.HasPrivateKey -and $_.NotAfter -gt (Get-Date) } |
        Select-Object -First 1
} finally { $store.Close() }
if (!$certificate) {
    Import-Module Microsoft.PowerShell.Security
    $certificateOptions = @{
        Subject = $subject
        Type = 'SSLServerAuthentication'
        KeyAlgorithm = 'RSA'
        KeyLength = 2048
        HashAlgorithm = 'SHA256'
        KeyExportPolicy = 'NonExportable'
        CertStoreLocation = 'Cert:\CurrentUser\My'
        NotAfter = (Get-Date).AddYears(5)
    }
    New-SelfSignedCertificate @certificateOptions | Out-Null
}

$staged = Join-Path $installFolder ([Guid]::NewGuid().ToString('N') + '.tmp')
try {
    Copy-Item -LiteralPath $source -Destination $staged
    Unblock-File -LiteralPath $staged
    if ([IO.File]::Exists($target)) {
        $backup = $staged + '.backup'
        [IO.File]::Replace($staged, $target, $backup)
        [IO.File]::Delete($backup)
    } else {
        [IO.File]::Move($staged, $target)
    }
} finally {
    if ([IO.File]::Exists($staged)) { [IO.File]::Delete($staged) }
}

$shell = New-Object -ComObject WScript.Shell
$link = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Programs')) 'MyMouseShare.lnk'))
$link.TargetPath = $target
$link.WorkingDirectory = $installFolder
$link.Save()
$startup = $shell.CreateShortcut((Join-Path ([Environment]::GetFolderPath('Startup')) 'MyMouseShare.lnk'))
$startup.TargetPath = $target
$startup.Arguments = '--startup'
$startup.WorkingDirectory = $installFolder
$startup.Save()
[void](New-Item -Path $settings -Force)
[void](New-ItemProperty -LiteralPath $settings -Name InstallDirectory -Value $installFolder -PropertyType String -Force)
Start-Process -FilePath $target -WorkingDirectory $installFolder


