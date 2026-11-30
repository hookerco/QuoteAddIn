[CmdletBinding()]
param([switch]$AsLibrary, [string]$LaunchInstalledHost)

$ErrorActionPreference = 'Stop'
$qbfcClsid = '{56289251-36CB-4F57-BB42-6DFE988804A8}'
$installerScriptPath = $PSCommandPath

function Set-CompanyIntranetSite {
    param([scriptblock]$WriteZoneAction = {
        param($path,$protocol,$zone)
        New-Item -Path $path -Force | Out-Null
        New-ItemProperty -Path $path -Name $protocol -PropertyType DWord -Value $zone -Force | Out-Null
    })
    & $WriteZoneAction 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Internet Settings\ZoneMap\Domains\proto-cam.local\act' 'https' 1
}

function Resolve-ServiceHostBridgeOrigin {
    param([string]$Origin)
    if ($Origin.TrimEnd('/') -iin @('http://APPSRV01:8742',
        'http://pc-vs-appfs01:8742', 'http://pc-vs-appfs01.proto-cam.local:8742',
        'http://act.proto-cam.local:8742')) {
        return 'https://act.proto-cam.local:8743'
    }
    return $Origin
}

function Get-OpportunityInstallSettings {
    param([hashtable]$Settings, [string]$ComputerName, [string]$Origin)
    if (!$Settings -or !$Settings.ContainsKey('QB_OPPORTUNITY_COMPUTER')) { return }
    $values = @{
        QB_OPPORTUNITY_COMPANY = $null
        QB_OPPORTUNITY_WORKBENCH = $null
        QB_OPPORTUNITY_SINCE = $null
        QUOTE_MODULEV2_QB_CONVERSION_TOKEN = $null
    }
    if ($Settings.ContainsKey('QB_OPPORTUNITY_FREIGHT_ITEMS')) {
        $values.QB_OPPORTUNITY_FREIGHT_ITEMS = $null
    }
    $selection = ([string]$Settings.QB_OPPORTUNITY_COMPUTER).Trim()
    if (!$ComputerName -or ($selection -ne '*' -and $ComputerName -ine $selection)) {
        return $values
    }
    $file = [string]$Settings.QB_OPPORTUNITY_COMPANY
    $start = [string]$Settings.QB_OPPORTUNITY_SINCE
    $date = [datetime]::MinValue
    $uri = $null
    if ($file -notmatch '^(?:[A-Za-z]:\\|\\\\[^\\]+\\[^\\]+\\).+\.qbw$' -or
        ![uri]::TryCreate($Origin,[UriKind]::Absolute,[ref]$uri) -or
        !($uri.Scheme -eq 'https' -or ($uri.IsLoopback -and $uri.Scheme -eq 'http')) -or $uri.UserInfo -or
        ![datetime]::TryParseExact($start,'yyyy-MM-dd',[cultureinfo]::InvariantCulture,
            [Globalization.DateTimeStyles]::None,[ref]$date) -or $date.Year -lt 1900) {
        throw 'Invalid opportunity watcher company path, Workbench origin, or start date.'
    }
    $tokenPath = [string]$Settings.QB_OPPORTUNITY_TOKEN_FILE
    if (!$tokenPath -or ![IO.Path]::IsPathRooted($tokenPath)) { throw 'Configure the opportunity token file path.' }
    try { $token = [IO.File]::ReadAllText($tokenPath).Trim() }
    catch [UnauthorizedAccessException] {
        if ($selection -ne '*') { throw }
        Write-Host 'Opportunity sync is disabled for this account.'
        return $values
    }
    if (!$token -or $token -match '\s') { throw 'The opportunity token file must contain one nonblank token.' }
    $values.QB_OPPORTUNITY_COMPANY = $file
    $values.QB_OPPORTUNITY_WORKBENCH = $Origin
    $values.QB_OPPORTUNITY_SINCE = $start
    $values.QUOTE_MODULEV2_QB_CONVERSION_TOKEN = $token
    if ($values.ContainsKey('QB_OPPORTUNITY_FREIGHT_ITEMS')) {
        $values.QB_OPPORTUNITY_FREIGHT_ITEMS = ([string]$Settings.QB_OPPORTUNITY_FREIGHT_ITEMS).Trim()
    }
    return $values
}

function Start-CurrentUserBridge {
    param([string]$HostPath,
        [scriptblock]$ReadUserSetting = { param($name) [Environment]::GetEnvironmentVariable($name,'User') },
        [scriptblock]$SetProcessSetting = { param($name,$value) [Environment]::SetEnvironmentVariable($name,$value,'Process') },
        [scriptblock]$StartAction = { param($path) Start-Process -FilePath $path -WorkingDirectory (Split-Path $path) -WindowStyle Normal })
    foreach ($name in @('QB_BRIDGE_ORIGIN','QB_BRIDGE_TOKEN','QB_BRIDGE_PORT','QB_QUOTE_SUBTOTAL_ITEM','QB_QUOTE_DISCOUNT_ITEM','QUOTE_MODULEV2_QB_CONNECTOR_CLI')) {
        $value = & $ReadUserSetting $name
        if ($null -ne $value) { & $SetProcessSetting $name $value }
    }
    # Clear stale inherited watcher settings on a reassigned workstation.
    foreach ($name in @('QB_OPPORTUNITY_COMPANY','QB_OPPORTUNITY_WORKBENCH','QB_OPPORTUNITY_SINCE','QB_OPPORTUNITY_FREIGHT_ITEMS','QUOTE_MODULEV2_QB_CONVERSION_TOKEN')) {
        & $SetProcessSetting $name (& $ReadUserSetting $name)
    }
    & $StartAction $HostPath
}

function Test-QbfcRegistered {
    foreach ($view in @([Microsoft.Win32.RegistryView]::Registry32,[Microsoft.Win32.RegistryView]::Registry64)) {
        $root = [Microsoft.Win32.RegistryKey]::OpenBaseKey([Microsoft.Win32.RegistryHive]::ClassesRoot,$view)
        try {
            $key = $root.OpenSubKey("CLSID\$qbfcClsid")
            if ($null -ne $key) { $key.Dispose(); return $true }
        }
        finally { $root.Dispose() }
    }
    return $false
}

function Ensure-QbfcPrerequisite {
    param(
        [Parameter(Mandatory=$true)][string]$SourcePath,
        [scriptblock]$TestRegisteredAction={ Test-QbfcRegistered },
        [scriptblock]$InstallAction={
            param($installerPath)
            (Start-Process -FilePath $installerPath -Verb RunAs -Wait -PassThru).ExitCode
        }
    )

    if (& $TestRegisteredAction) { return 'AlreadyInstalled' }
    $installerPath = Join-Path (Split-Path -Parent $SourcePath) 'QBFC14_0installer.exe'
    if (-not (Test-Path -LiteralPath $installerPath -PathType Leaf)) {
        throw "QuickBooks Foundation Classes are missing, and the installer was not found: $installerPath"
    }

    Write-Host 'QuickBooks Foundation Classes are missing. Starting the QBFC 14 installer...'
    $exitCode = & $InstallAction $installerPath
    if ($exitCode -notin @(0,1641,3010)) { throw "QBFC 14 installation failed with exit code $exitCode." }
    if (-not (& $TestRegisteredAction)) {
        throw 'QBFC 14 installation completed, but its COM class is still not registered. Restart Windows and run this installer again.'
    }
    return 'Installed'
}

function Test-SafeReleasePath {
    param([Parameter(Mandatory=$true)][string]$Path)
    if ([IO.Path]::IsPathRooted($Path)) { return $false }
    $parts = $Path.Replace('/','\').Split([char]'\')
    if ($parts.Count -eq 0) { return $false }
    foreach ($part in $parts) {
        if ($part -eq '.' -or $part -eq '..' -or [string]::IsNullOrWhiteSpace($part) -or
            $part.IndexOfAny([IO.Path]::GetInvalidFileNameChars()) -ge 0) { return $false }
    }
    return $true
}

function Test-ServiceHostReleaseManifest {
    param([Parameter(Mandatory=$true)]$Manifest)
    if ([int]$Manifest.schema_version -ne 1 -or [string]::IsNullOrWhiteSpace([string]$Manifest.release_id)) {
        throw 'Unsupported or incomplete release manifest.'
    }
    $seen = @{}
    foreach ($entry in @($Manifest.files)) {
        $relative = [string]$entry.path
        if (-not (Test-SafeReleasePath $relative) -or [long]$entry.length -lt 0 -or [string]$entry.sha256 -notmatch '^[A-Fa-f0-9]{64}$') {
            throw "Invalid release manifest entry: $relative"
        }
        $key = $relative.Replace('\','/').ToLowerInvariant()
        if ($seen.ContainsKey($key)) { throw "Duplicate release manifest entry: $relative" }
        $seen[$key] = $true
    }
    foreach ($required in @('quickbooksservicehost.exe','quickbooksconnectorcli.exe')) {
        if (-not $seen.ContainsKey($required)) { throw "Release manifest is missing required file: $required" }
    }
    $manager = $Manifest.manager
    if ($null -eq $manager -or [string]$manager.path -ne 'service_host_manager.ps1' -or
        [long]$manager.length -lt 0 -or [string]$manager.sha256 -notmatch '^[A-Fa-f0-9]{64}$') {
        throw 'Release manifest has an invalid manager entry.'
    }
    return $true
}

function Get-ServiceHostProcessPath {
    param($Process)
    try { return [string]$Process.Path } catch { return '' }
}

function Invoke-WithInstallerMutex {
    param([Parameter(Mandatory=$true)][string]$Name,[Parameter(Mandatory=$true)][scriptblock]$Action)
    $mutex = New-Object Threading.Mutex($false,$Name)
    $acquired = $false
    try {
        $acquired = $mutex.WaitOne(30000)
        if (-not $acquired) { throw 'Timed out waiting for another service host installation.' }
        & $Action
    }
    finally {
        if ($acquired) { $mutex.ReleaseMutex() }
        $mutex.Dispose()
    }
}

function Invoke-ServiceHostInstall {
    [CmdletBinding()]
    param(
        [Parameter(Mandatory=$true)][string]$SourcePath,
        [Parameter(Mandatory=$true)][string]$InstallPath,
        [Parameter(Mandatory=$true)][string]$StatePath,
        [Parameter(Mandatory=$true)][string]$CurrentUserDesktopPath,
        [scriptblock]$SetEnvironmentVariableAction = { param($name,$value) [Environment]::SetEnvironmentVariable($name,$value,[EnvironmentVariableTarget]::User) },
        [scriptblock]$ReadEnvironmentVariableAction = { param($name) [Environment]::GetEnvironmentVariable($name,'User') },
        [scriptblock]$ConfigureIntranetAction = { Set-CompanyIntranetSite },
        [scriptblock]$CreateShortcutAction = {
            param($shortcutPath,$targetPath,$workingDirectory,$arguments)
            $shell = New-Object -ComObject WScript.Shell
            $shortcut = $shell.CreateShortcut($shortcutPath)
            $shortcut.TargetPath = $targetPath
            $shortcut.WorkingDirectory = $workingDirectory
            if (-not [string]::IsNullOrWhiteSpace([string]$arguments)) { $shortcut.Arguments = $arguments }
            $shortcut.Save()
        },
        [scriptblock]$GetProcessesAction = { @(Get-Process -Name QuickBooksServiceHost -ErrorAction SilentlyContinue) },
        [scriptblock]$StopProcessAction = { param($process) Stop-Process -Id $process.Id -ErrorAction Stop },
        [scriptblock]$DelayAction = { param($milliseconds) Start-Sleep -Milliseconds $milliseconds },
        [scriptblock]$EnsureDirectoryAction = { param($path) New-Item -ItemType Directory -Force -Path $path | Out-Null },
        [scriptblock]$CopyFileAction = { param($source,$destination) Copy-Item -LiteralPath $source -Destination $destination -Force },
        [scriptblock]$MovePathAction = { param($source,$destination) Move-Item -LiteralPath $source -Destination $destination -Force },
        [scriptblock]$RemovePathAction = { param($path,$recurse) Remove-Item -LiteralPath $path -Force -Recurse:$recurse -ErrorAction SilentlyContinue },
        [scriptblock]$MutexAction = { param($name,$action) Invoke-WithInstallerMutex -Name $name -Action $action }
    )

    $launcherSource = $installerScriptPath
    if (-not (Test-Path -LiteralPath $SourcePath -PathType Container)) { throw "Source path does not exist: $SourcePath" }
    if ([string]::IsNullOrWhiteSpace($InstallPath) -or [string]::IsNullOrWhiteSpace($StatePath) -or [string]::IsNullOrWhiteSpace($CurrentUserDesktopPath)) {
        throw 'Install, state, and current-user desktop paths are required.'
    }
    $utilityInstallerPath = Join-Path (Split-Path -Parent $SourcePath) 'Install-QBUtility.bat'
    if (-not (Test-Path -LiteralPath $utilityInstallerPath -PathType Leaf)) {
        throw "Quote / QuickBooks utility installer does not exist: $utilityInstallerPath"
    }

    $manifestPath = Join-Path $SourcePath 'release.manifest.json'
    $manifestBytesBefore = [IO.File]::ReadAllBytes($manifestPath)
    $manifest = [Text.Encoding]::UTF8.GetString($manifestBytesBefore) | ConvertFrom-Json
    Test-ServiceHostReleaseManifest $manifest | Out-Null
    if ((Get-FileHash -LiteralPath $manifestPath -Algorithm SHA256).Hash -ne
        ([BitConverter]::ToString(([Security.Cryptography.SHA256]::Create().ComputeHash($manifestBytesBefore))).Replace('-',''))) {
        throw 'Release manifest changed during validation.'
    }

    & $EnsureDirectoryAction $StatePath
    $transactionsPath = Join-Path $StatePath 'Transactions'
    & $EnsureDirectoryAction $transactionsPath
    $stageRoot = Join-Path $transactionsPath ([guid]::NewGuid().ToString('N'))
    $stagePayload = Join-Path $stageRoot 'Payload'
    $stageManager = Join-Path $stageRoot 'Manager\service_host_manager.ps1'
    $stageManifest = Join-Path $stageRoot 'release.manifest.json'
    & $EnsureDirectoryAction $stagePayload
    & $EnsureDirectoryAction (Split-Path -Parent $stageManager)

    try {
        foreach ($entry in @($manifest.files)) {
            $source = Join-Path $SourcePath ([string]$entry.path)
            $target = Join-Path $stagePayload ([string]$entry.path)
            & $EnsureDirectoryAction (Split-Path -Parent $target)
            & $CopyFileAction $source $target
            if ([long](Get-Item -LiteralPath $target).Length -ne [long]$entry.length -or
                (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne [string]$entry.sha256) {
                throw "Staged file verification failed: $($entry.path)"
            }
        }
        $managerSource = Join-Path $SourcePath ([string]$manifest.manager.path)
        & $CopyFileAction $managerSource $stageManager
        if ([long](Get-Item -LiteralPath $stageManager).Length -ne [long]$manifest.manager.length -or
            (Get-FileHash -LiteralPath $stageManager -Algorithm SHA256).Hash -ne [string]$manifest.manager.sha256) {
            throw 'Staged manager verification failed: service_host_manager.ps1'
        }
        [IO.File]::WriteAllBytes($stageManifest,$manifestBytesBefore)

        $bridge = @{ QB_BRIDGE_TOKEN=''; QB_BRIDGE_ORIGIN='https://act.proto-cam.local:8743'; QB_BRIDGE_PORT='8788'; QB_QUOTE_SUBTOTAL_ITEM=''; QB_QUOTE_DISCOUNT_ITEM='' }
        $loaded = @{}
        $bridgeSettingsPath = Join-Path $SourcePath 'bridge.settings.psd1'
        if (Test-Path -LiteralPath $bridgeSettingsPath -PathType Leaf) {
            $loaded = Import-PowerShellDataFile -LiteralPath $bridgeSettingsPath
            foreach ($key in @($bridge.Keys)) {
                if ($loaded.ContainsKey($key) -and -not [string]::IsNullOrWhiteSpace([string]$loaded[$key])) { $bridge[$key]=[string]$loaded[$key] }
            }
        } else { Write-Warning 'bridge.settings.psd1 was not found next to the installer; using defaults (blank token).' }
        # Migrate only known company addresses; preserve intentionally custom origins.
        $bridge.QB_BRIDGE_ORIGIN = Resolve-ServiceHostBridgeOrigin $bridge.QB_BRIDGE_ORIGIN

        $watcher = Get-OpportunityInstallSettings $loaded $env:COMPUTERNAME $bridge.QB_BRIDGE_ORIGIN
        $hostPath = Join-Path $InstallPath 'QuickBooksServiceHost.exe'
        $connectorPath = Join-Path $InstallPath 'QuickBooksConnectorCli.exe'
        $managerTarget = Join-Path $StatePath 'Manager\service_host_manager.ps1'
        $installedManifest = Join-Path $StatePath 'release.manifest.json'
        $previous = Join-Path $StatePath 'Previous'
        $previousPayload = Join-Path $previous 'Payload'
        $previousManager = Join-Path $previous 'Manager\service_host_manager.ps1'
        $previousManifest = Join-Path $previous 'release.manifest.json'
        $hostShortcutPath = Join-Path $CurrentUserDesktopPath 'QuickBooksServiceHost.lnk'
        $updaterShortcutPath = Join-Path $CurrentUserDesktopPath 'Update QB Utility.lnk'

        $mutation = {
            $previousWatcher = @{}
            $previousPrepared = $false
            $currentMoved = $false
            $candidatePromoted = $false
            try {
                $allHosts = @(& $GetProcessesAction)
                foreach ($process in $allHosts) {
                    $processPath = try { [string]$process.Path } catch { '' }
                    if ($processPath -ine $hostPath) {
                        throw "A service host is running outside the current-user install path. Run migrate_legacy_service_host.ps1 first: $processPath"
                    }
                    & $StopProcessAction $process
                }
                for ($attempt=0; $attempt -lt 50 -and @(& $GetProcessesAction).Count -gt 0; $attempt++) { & $DelayAction 100 }
                if (@(& $GetProcessesAction).Count -gt 0) { throw "Installed host process did not exit: $hostPath" }

                if (Test-Path -LiteralPath $previous) { & $RemovePathAction $previous $true }
                & $EnsureDirectoryAction (Split-Path -Parent $previousManager)
                if (Test-Path -LiteralPath $managerTarget -PathType Leaf) { & $CopyFileAction $managerTarget $previousManager }
                if (Test-Path -LiteralPath $installedManifest -PathType Leaf) { & $CopyFileAction $installedManifest $previousManifest }
                $previousPrepared = $true
                if (Test-Path -LiteralPath $InstallPath -PathType Container) {
                    & $MovePathAction $InstallPath $previousPayload
                    $currentMoved = $true
                }
                & $EnsureDirectoryAction (Split-Path -Parent $InstallPath)
                & $MovePathAction $stagePayload $InstallPath
                $candidatePromoted = $true
                if (Test-Path -LiteralPath $managerTarget) { & $RemovePathAction $managerTarget $false }
                & $EnsureDirectoryAction (Split-Path -Parent $managerTarget)
                & $MovePathAction $stageManager $managerTarget
                if (Test-Path -LiteralPath $installedManifest) { & $RemovePathAction $installedManifest $false }
                & $MovePathAction $stageManifest $installedManifest

                foreach ($entry in @($manifest.files)) {
                    $target = Join-Path $InstallPath ([string]$entry.path)
                    if ([long](Get-Item -LiteralPath $target).Length -ne [long]$entry.length -or
                        (Get-FileHash -LiteralPath $target -Algorithm SHA256).Hash -ne [string]$entry.sha256) {
                        throw "Installed file verification failed: $($entry.path)"
                    }
                }
                & $SetEnvironmentVariableAction 'QUOTE_MODULEV2_QB_CONNECTOR_CLI' $connectorPath
                foreach ($key in @('QB_BRIDGE_TOKEN','QB_BRIDGE_ORIGIN','QB_BRIDGE_PORT','QB_QUOTE_SUBTOTAL_ITEM','QB_QUOTE_DISCOUNT_ITEM')) { & $SetEnvironmentVariableAction $key $bridge[$key] }
                # Refresh user settings on launch even when Explorer inherited the old origin.
                $launcherPath = Join-Path $StatePath 'launch_service_host.ps1'
                & $CopyFileAction $launcherSource $launcherPath
                $powershellPath = Join-Path $env:WINDIR 'System32\WindowsPowerShell\v1.0\powershell.exe'
                $launchArguments = '-NoProfile -WindowStyle Hidden -ExecutionPolicy Bypass -File "' + $launcherPath + '" -LaunchInstalledHost "' + $hostPath + '"'
                & $CreateShortcutAction $hostShortcutPath $powershellPath $InstallPath $launchArguments
                & $CreateShortcutAction $updaterShortcutPath $utilityInstallerPath (Split-Path -Parent $utilityInstallerPath) ''
                if ($bridge.QB_BRIDGE_ORIGIN -eq 'https://act.proto-cam.local:8743') {
                    & $ConfigureIntranetAction
                    Write-Host 'Company HTTPS hostname added to your Local Intranet sites. Save browser work, restart Edge using edge://restart, then reopen Quote Workbench. Company browser policies may override this setting.'
                }
                if ($null -ne $watcher) {
                    foreach ($name in $watcher.Keys) { $previousWatcher[$name] = & $ReadEnvironmentVariableAction $name }
                    # Enable last so a partially configured seat cannot scan.
                    & $SetEnvironmentVariableAction 'QB_OPPORTUNITY_COMPANY' $null
                    foreach ($name in $watcher.Keys) {
                        if ($name -ne 'QB_OPPORTUNITY_COMPANY') { & $SetEnvironmentVariableAction $name $watcher[$name] }
                    }
                    if ($watcher.QB_OPPORTUNITY_COMPANY) {
                        & $SetEnvironmentVariableAction 'QB_OPPORTUNITY_COMPANY' $watcher.QB_OPPORTUNITY_COMPANY
                    }
                }
            }
            catch {
                $failure = $_
                try {
                    if ($previousWatcher.Count) {
                        & $SetEnvironmentVariableAction 'QB_OPPORTUNITY_COMPANY' $null
                        foreach ($name in $previousWatcher.Keys) {
                            if ($name -ne 'QB_OPPORTUNITY_COMPANY') { & $SetEnvironmentVariableAction $name $previousWatcher[$name] }
                        }
                        & $SetEnvironmentVariableAction 'QB_OPPORTUNITY_COMPANY' $previousWatcher.QB_OPPORTUNITY_COMPANY
                    }
                    if ($candidatePromoted -and (Test-Path -LiteralPath $InstallPath)) { & $RemovePathAction $InstallPath $true }
                    if ($currentMoved -and (Test-Path -LiteralPath $previousPayload)) { & $MovePathAction $previousPayload $InstallPath }
                    if ($previousPrepared) {
                        if (Test-Path -LiteralPath $managerTarget) { & $RemovePathAction $managerTarget $false }
                        if (Test-Path -LiteralPath $previousManager) { & $EnsureDirectoryAction (Split-Path -Parent $managerTarget); & $MovePathAction $previousManager $managerTarget }
                        if (Test-Path -LiteralPath $installedManifest) { & $RemovePathAction $installedManifest $false }
                        if (Test-Path -LiteralPath $previousManifest) { & $MovePathAction $previousManifest $installedManifest }
                    }
                } catch { $failure.Exception.Data['RollbackFailure']=$_.Exception.Message }
                throw $failure
            }
        }.GetNewClosure()
        & $MutexAction 'Local\QuickBooksServiceHostInstall' $mutation | Out-Null

        if ([string]::IsNullOrWhiteSpace($bridge.QB_BRIDGE_TOKEN)) {
            Write-Warning 'QB_BRIDGE_TOKEN is blank - the QuickBooks bridge will reject all requests with 403 until settings are supplied and the host is started manually.'
        }
        return [pscustomobject]@{
            HostPath=$hostPath
            ConnectorPath=$connectorPath
            ManagerPath=$managerTarget
            ShortcutPath=$hostShortcutPath
            UpdaterShortcutPath=$updaterShortcutPath
            Phase='Installed'
        }
    }
    finally {
        if (Test-Path -LiteralPath $stageRoot) { & $RemovePathAction $stageRoot $true }
    }
}

if ($AsLibrary) { return }
if ($LaunchInstalledHost) { Start-CurrentUserBridge -HostPath $LaunchInstalledHost; return }

$qbfcStatus = Ensure-QbfcPrerequisite -SourcePath $PSScriptRoot.Trim()
Write-Output "QBFC 14 prerequisite: $qbfcStatus"
$localAppData = [Environment]::GetFolderPath('LocalApplicationData')
$destinationPath = Join-Path (Join-Path $localAppData 'Programs') 'QuickBooksServiceHost'
$statePath = Join-Path $localAppData 'QuickBooksServiceHost'
$desktopPath = [Environment]::GetFolderPath('DesktopDirectory')
$result = Invoke-ServiceHostInstall -SourcePath $PSScriptRoot.Trim() -InstallPath $destinationPath -StatePath $statePath -CurrentUserDesktopPath $desktopPath
Write-Output "Destination Path: $destinationPath"
Write-Output "Target Path: $($result.HostPath)"
Write-Output "Connector CLI Path: $($result.ConnectorPath)"
Write-Output "Manager Path: $($result.ManagerPath)"
Write-Output "Shortcut Path: $($result.ShortcutPath)"
Write-Output "Updater Shortcut Path: $($result.UpdaterShortcutPath)"
Write-Host 'Installation complete. Start the QuickBooks Service Host manually from the current-user shortcut when QuickBooks is running as this same normal user.'
