param(
    [Parameter(Mandatory=$true)][string]$Installer,
    [Parameter(Mandatory=$true)][string]$ExpectedExe
)
$ErrorActionPreference = "Stop"
$installerPath = (Resolve-Path $Installer).Path
$expected = (Get-FileHash $ExpectedExe -Algorithm SHA256).Hash
$installDir = Join-Path $env:TEMP ("PlanMeter-Setup-Verification-" + [Guid]::NewGuid().ToString("N"))
$startup = Join-Path ([Environment]::GetFolderPath("Startup")) "PlanMeter.lnk"
$programs = Join-Path ([Environment]::GetFolderPath("Programs")) "PlanMeter"
$registration = "HKCU:\Software\PlanMeter\Installer"
$uninstallRegistration = "HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\PlanMeter"
# This verifier is for clean disposable Windows CI only; refuse to touch existing user installs.
if ((Test-Path $startup) -or (Test-Path $registration) -or (Test-Path $uninstallRegistration) -or (Test-Path $programs)) {
    throw "Refusing to test against existing PlanMeter installation or startup state"
}
$data = Join-Path $env:LOCALAPPDATA "PlanMeter"
$createdData = !(Test-Path $data)
if (!$createdData) { throw "Refusing to use an existing PlanMeter user data directory" }
New-Item -ItemType Directory -Path $data | Out-Null
$marker = Join-Path $data "synthetic-install-test.txt"
Set-Content $marker "preserve me" -NoNewline
# TEMP may use an 8.3 short name while WScript expands it to a long path.
Add-Type -TypeDefinition @'
using System;
using System.Text;
using System.Runtime.InteropServices;
public static class PlanMeterCanonicalPath {
    [DllImport("kernel32.dll", CharSet=CharSet.Unicode, SetLastError=true)]
    public static extern uint GetLongPathName(string shortPath, StringBuilder longPath, uint capacity);
}
'@
function Get-CanonicalPath([string]$Path) {
    if ([string]::IsNullOrWhiteSpace($Path) -or !(Test-Path -LiteralPath $Path)) { throw "Missing target: $Path" }
    $buffer = [System.Text.StringBuilder]::new(32768)
    $result = [PlanMeterCanonicalPath]::GetLongPathName([System.IO.Path]::GetFullPath($Path), $buffer, $buffer.Capacity)
    if ($result -eq 0 -or $result -ge $buffer.Capacity) { throw "Cannot resolve target: $Path" }
    return $buffer.ToString()
}
function Install-Candidate {
    # NSIS /D must be final; quote executable path via Start-Process FilePath.
    $p = Start-Process -FilePath $installerPath -ArgumentList "/S /D=$installDir" -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Setup returned $($p.ExitCode)" }
}
try {
    Install-Candidate
    $exe = Join-Path $installDir "PlanMeter.exe"
    if (!(Test-Path $exe) -or (Get-FileHash $exe -Algorithm SHA256).Hash -ne $expected) { throw "Installed executable differs from publish" }
    if ((Get-ItemProperty $registration).InstallLocation -ne $installDir) { throw "Installer registration missing" }
    if (!(Test-Path (Join-Path $programs "PlanMeter.lnk"))) { throw "Start Menu shortcut missing" }
    if (Test-Path $startup) { throw "Startup was unexpectedly enabled" }
    # Simulate preexisting user's explicit opt-in and ensure upgrade preserves it.
    $shell = New-Object -ComObject WScript.Shell
    $link = $shell.CreateShortcut($startup)
    # Model an old portable shortcut, so the upgrade must actually retarget it.
    $link.TargetPath = (Resolve-Path $ExpectedExe).Path
    $link.Save()
    Install-Candidate
    $link = $shell.CreateShortcut($startup)
    $actual = Get-CanonicalPath $link.TargetPath
    $expectedTarget = Get-CanonicalPath $exe
    Write-Host "Startup target after upgrade: $actual; expected: $expectedTarget"
    if (![string]::Equals($actual,$expectedTarget,[StringComparison]::OrdinalIgnoreCase) -or
        (Get-FileHash $actual -Algorithm SHA256).Hash -ne $expected) { throw "Startup target not maintained by upgrade" }
    if ((Get-Content $marker -Raw) -ne "preserve me") { throw "Setup modified user data" }
    $uninstaller = Join-Path $installDir "Uninstall.exe"
    $p = Start-Process -FilePath $uninstaller -ArgumentList "/S" -Wait -PassThru
    if ($p.ExitCode -ne 0) { throw "Uninstall returned $($p.ExitCode)" }
    # NSIS copies its uninstaller to a temp filename before removal.
    for ($i=0; $i -lt 30 -and (Test-Path $exe); $i++) { Start-Sleep -Milliseconds 250 }
    if ((Test-Path $exe) -or (Test-Path $startup) -or (Test-Path $registration) -or (Test-Path $uninstallRegistration) -or (Test-Path $programs)) { throw "Uninstall did not remove installed app/shortcuts/registration" }
    if ((Get-Content $marker -Raw) -ne "preserve me") { throw "Uninstall failed to retain user data" }
    Write-Host "PLANMETER_SETUP_OK install=ok hash=ok startup_default_off=ok upgrade_preserve=ok uninstall=ok userdata=preserved synthetic_only=true"
}
finally {
    if (Test-Path $marker) { Remove-Item $marker -Force }
    if ($createdData -and (Test-Path $data) -and !(Get-ChildItem $data -Force)) { Remove-Item $data -Force }
}
