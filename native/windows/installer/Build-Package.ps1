# The public release runs on a fresh runner. Only this step receives the encrypted PFX.
param([switch] $Sign)
$ErrorActionPreference = 'Stop'
if (!$IsWindows -or $env:RUNNER_ENVIRONMENT -ne 'github-hosted') {
    throw 'Packaging includes a real upgrade test. Use a disposable GitHub-hosted Windows runner.'
}
if ($Sign) {
    if (!$env:WINDOWS_SIGNING_PFX -or !$env:WINDOWS_SIGNING_PASSWORD) {
        throw 'Windows release signing secrets are missing.'
    }
    $pfx = [Convert]::FromBase64String($env:WINDOWS_SIGNING_PFX)
    $password = ConvertTo-SecureString $env:WINDOWS_SIGNING_PASSWORD -AsPlainText -Force
    # Do not pass credentials to Python, SignTool, Inno Setup, the installer or the app.
    Remove-Item Env:WINDOWS_SIGNING_PFX, Env:WINDOWS_SIGNING_PASSWORD
}
[string]$version = ((python -B scripts/native/release_version.py) -match '^display=') -replace '^display=', ''
if ($LASTEXITCODE -or !$version) { throw 'Missing release version' }
$source = "$env:RUNNER_TEMP/viora-windows-release"
$dist = "$env:RUNNER_TEMP/distribution"
$setup = "$dist/Viora-$version-windows-setup.exe"
$zip = "$dist/Viora-$version-windows-portable.zip"
$files = 'Viora.Native.Windows.exe', 'Viora.Native.Windows.dll', 'viora_core.dll', 'viora_engine.dll'
$iscc = "${env:ProgramFiles(x86)}\Inno Setup 6\ISCC.exe"
if (!(Test-Path $iscc)) {
    if ($Sign) { throw 'Release runner must have Inno Setup 6 preinstalled.' }
    choco install innosetup -y --no-progress
    if ($LASTEXITCODE) { throw 'Inno Setup installation failed.' }
}
New-Item -ItemType Directory -Force $dist | Out-Null
$options = @("/DAppVersion=$version", "/DSourceDir=$source", "/DOutputDir=$dist")
try {
    if ($Sign) {
        $tool = Get-ChildItem "${env:ProgramFiles(x86)}\Windows Kits\10\bin\10.*\x64\signtool.exe" |
            Sort-Object { [version]$_.Directory.Parent.Name } -Descending | Select-Object -First 1
        if (!$tool) { throw 'Windows SDK SignTool not found.' }
        $public = [Security.Cryptography.X509Certificates.X509Certificate2]::CreateFromPem(
            [IO.File]::ReadAllText("$PSScriptRoot/viora-signing.pem"))
        $pin = $public.GetCertHashString('SHA256')
        $tmp = New-TemporaryFile
        [IO.File]::WriteAllBytes($tmp.FullName, $pfx)
        $cert = Import-PfxCertificate -FilePath $tmp.FullName -CertStoreLocation Cert:\CurrentUser\My -Password $password
        if (!$cert.HasPrivateKey -or $cert.GetCertHashString('SHA256') -ne $pin) {
            throw 'Signing certificate does not match viora-signing.pem.'
        }
        $signArgs = @('sign', '/sha1', $cert.Thumbprint, '/fd', 'SHA256', '/tr', 'http://timestamp.digicert.com', '/td', 'SHA256')
        foreach ($file in $files) {
            & $tool.FullName @signArgs "$source/$file"
            if ($LASTEXITCODE) { throw "Failed to sign and timestamp $file" }
        }
        # ISCC expands $f to the quoted filename of each setup and uninstaller binary.
        $env:PATH = "$($tool.DirectoryName);$env:PATH"
        $options += '/DVioraSign', ('/Sviora=signtool.exe ' + ($signArgs -join ' ') + ' $f')
    }
    & $iscc @options "$PSScriptRoot/viora.iss"
    if ($LASTEXITCODE) { throw 'Inno Setup build failed.' }
} finally {
    if ($Sign) {
        if ($tmp) { Remove-Item -LiteralPath $tmp.FullName -Force }
        $password.Dispose()
        [Array]::Clear($pfx, 0, $pfx.Length)
        if ($cert) { Remove-Item -LiteralPath "Cert:\CurrentUser\My\$($cert.Thumbprint)" -DeleteKey -Force }
    }
}

# Exercise the default Windows trust policy during installation, just as on a user's PC.
& "$PSScriptRoot/Test-Upgrade.ps1" -Installer $setup -Version $version
[IO.Compression.ZipFile]::CreateFromDirectory($source, $zip)
python -B scripts/native/verify_artifact.py windows $zip --require-rust --require-winui-xbf
if ($LASTEXITCODE) { throw 'Invalid portable Windows ZIP.' }
if (!$Sign) { return }

$installed = (Get-ItemProperty 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{1E6A7C84-E0FD-473C-8D9B-D76936AB5E5B}_is1').InstallLocation
if (!$installed) { throw 'No installation directory found after the upgrade.' }
$portable = "$env:RUNNER_TEMP/verify-portable"
[IO.Compression.ZipFile]::ExtractToDirectory($zip, $portable)
$verify = @($setup, (Join-Path $installed 'unins000.exe'))
foreach ($file in $files) {
    $path = Join-Path $portable $file
    if ((Get-FileHash $path).Hash -ne (Get-FileHash (Join-Path $installed $file)).Hash) {
        throw "Installed and portable $file differ."
    }
    $verify += $path
}
# Trust only the checked-in public certificate, temporarily on this disposable CI VM.
# No certificate is installed by Viora or its setup program.
$roots = [Security.Cryptography.X509Certificates.X509Store]::new('Root', 'LocalMachine')
$roots.Open('ReadWrite')
try {
    if ($roots.Certificates.Contains($public)) { throw 'Unexpected pre-existing trust for the release certificate.' }
    $roots.Add($public)
    try {
        foreach ($path in $verify) {
            $sig = Get-AuthenticodeSignature -LiteralPath $path
            if ($sig.Status -ne 'Valid' -or $sig.SignatureType -ne 'Authenticode' -or
                !$sig.TimeStamperCertificate -or $sig.SignerCertificate.GetCertHashString('SHA256') -ne $pin) {
                throw "Invalid or unexpected Authenticode signature on $path ($($sig.StatusMessage))"
            }
            Write-Output "Verified signed and timestamped $(Split-Path $path -Leaf) with SHA256 $pin"
        }
    } finally { $roots.Remove($public) }
} finally { $roots.Dispose() }
