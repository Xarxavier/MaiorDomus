<#
.SYNOPSIS
    Installs, updates or removes the Maiordomus agent for the current Windows user.

.DESCRIPTION
    Served by a Maiordomus server at /install.ps1, with that server's URL filled in. Run it with
        irm https://maiordomus.example.com/install.ps1 | iex
    or, to pass options,
        & ([scriptblock]::Create((irm https://maiordomus.example.com/install.ps1))) -NoAutostart

    It downloads the agent build published by the same server, verifies its SHA-256, installs it in
    %LOCALAPPDATA%\Programs\maiordomus-agent, adds that folder to the user PATH, configures the
    agent through its own "config set" command and, unless told otherwise, starts it at logon and
    installs the Maiordomus plugin into Claude Code. Running it again updates the agent.
    Nothing needs administrator rights and nothing outside the current user's profile is changed.

.PARAMETER Token
    Personal access token (mdt_...) from the panel. Without it the script asks for it (input hidden),
    unless a token is already configured. A token typed on the command line stays in the PowerShell
    history; prefer the prompt.

.PARAMETER WorkingDirectory
    Folder Claude Code runs in. Default: %USERPROFILE%\maiordomus-work (only applied on first install
    or when given explicitly, so an update keeps your choice).

.PARAMETER NoAutostart
    Do not register the agent to start at logon and do not start it now.

.PARAMETER NoPlugin
    Do not add the Maiordomus marketplace and plugin to Claude Code.

.PARAMETER Uninstall
    Stop the agent and remove it, its logon entry and its PATH entry. The configuration (with the
    token) and the working directory are kept unless you confirm their removal.
#>
param(
    [string]$Token,
    [string]$WorkingDirectory,
    [switch]$NoAutostart,
    [switch]$NoPlugin,
    [switch]$Uninstall
)

# Everything runs inside this script block so that "irm | iex", which executes in the caller's
# scope, leaves no variables, preferences or functions behind in the user's session.
& {
    param(
        [string]$Token,
        [string]$WorkingDirectory,
        [bool]$NoAutostart,
        [bool]$NoPlugin,
        [bool]$Uninstall
    )

    Set-StrictMode -Version 2
    $ErrorActionPreference = 'Stop'
    # Windows PowerShell 5.1 renders a progress bar per downloaded chunk, which slows downloads down.
    $ProgressPreference = 'SilentlyContinue'

    # Filled in by the server that served this script (see InstallScript.cs).
    $ServerUrl = '{{SERVER_URL}}'
    $RepositoryUrl = '{{REPOSITORY_URL}}'

    $AgentName = 'maiordomus-agent'
    $InstallDir = Join-Path $env:LOCALAPPDATA "Programs\$AgentName"
    $ExePath = Join-Path $InstallDir "$AgentName.exe"
    $RunKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
    $RunValueName = 'MaiordomusAgent'
    $DefaultWorkingDirectory = Join-Path $env:USERPROFILE 'maiordomus-work'

    function Write-Step([string]$Message) { Write-Host "==> $Message" -ForegroundColor Cyan }
    function Write-Note([string]$Message) { Write-Host "    $Message" }
    function Write-Warn([string]$Message) { Write-Host "    warning: $Message" -ForegroundColor Yellow }

    function Assert-ServerUrl {
        $uri = $null
        if ($ServerUrl -like '*{{*' -or -not [Uri]::TryCreate($ServerUrl, [UriKind]::Absolute, [ref]$uri)) {
            throw 'This script was not rendered by a Maiordomus server. Run: irm https://<your server>/install.ps1 | iex'
        }
        # The token travels to this server on every request: plain http is only acceptable on this machine.
        if ($uri.Scheme -ne 'https' -and -not ($uri.Scheme -eq 'http' -and $uri.IsLoopback)) {
            throw "Refusing to install from $ServerUrl : the server must use https (http is allowed for localhost only)."
        }
    }

    function Invoke-Agent([string[]]$Arguments) {
        & $ExePath @Arguments
        if ($LASTEXITCODE -ne 0) {
            throw "'$AgentName $($Arguments[0]) $($Arguments[1])' failed with exit code $LASTEXITCODE."
        }
    }

    function Stop-Agent {
        # Only the agent installed here: another copy elsewhere (a developer build) is left alone.
        $running = @(Get-Process -Name $AgentName -ErrorAction SilentlyContinue | Where-Object {
                $_.Path -and ([IO.Path]::GetFullPath($_.Path) -ieq [IO.Path]::GetFullPath($ExePath))
            })
        foreach ($process in $running) {
            Write-Note "Stopping the running agent (process $($process.Id))"
            # /T also ends a Claude Code run the agent started, as Ctrl+C would.
            & taskkill.exe /PID $process.Id /T /F | Out-Null
            Wait-Process -Id $process.Id -Timeout 15 -ErrorAction SilentlyContinue
        }
    }

    function Get-UserPathEntries {
        # Read the raw value so entries such as %USERPROFILE%\bin are kept unexpanded on write.
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment')
        try {
            $raw = [string]$key.GetValue('Path', '', [Microsoft.Win32.RegistryValueOptions]::DoNotExpandEnvironmentNames)
        } finally {
            $key.Close()
        }
        return @($raw -split ';' | Where-Object { $_ -ne '' })
    }

    function Set-UserPathEntries([string[]]$Entries) {
        $key = [Microsoft.Win32.Registry]::CurrentUser.OpenSubKey('Environment', $true)
        try {
            $key.SetValue('Path', ($Entries -join ';'), [Microsoft.Win32.RegistryValueKind]::ExpandString)
        } finally {
            $key.Close()
        }
        # Deleting an unset variable through .NET broadcasts WM_SETTINGCHANGE, so new terminals see
        # the PATH change without signing out.
        [Environment]::SetEnvironmentVariable('MAIORDOMUS_AGENT_PATH_REFRESH', $null, 'User')
    }

    function Test-SamePath([string]$Left, [string]$Right) {
        return ([Environment]::ExpandEnvironmentVariables($Left).TrimEnd('\') -ieq $Right.TrimEnd('\'))
    }

    function Read-AgentConfig {
        # The agent's own file (it may hold the token): only read in memory, never copied.
        $path = (& $ExePath config path)
        if ($LASTEXITCODE -ne 0 -or -not $path -or -not (Test-Path -LiteralPath $path)) {
            return $null
        }
        return [pscustomobject]@{
            Path   = [string]$path
            Values = (Get-Content -LiteralPath $path -Raw | ConvertFrom-Json)
        }
    }

    function Get-Field($Object, [string]$Name) {
        # Strict mode throws on a missing property; a missing or blank field reads as $null instead.
        if ($null -eq $Object) { return $null }
        $property = $Object.PSObject.Properties[$Name]
        if ($null -eq $property -or [string]::IsNullOrWhiteSpace([string]$property.Value)) { return $null }
        return [string]$property.Value
    }

    function Get-ConfigValue($Config, [string]$Name) {
        if ($null -eq $Config) { return $null }
        return Get-Field $Config.Values $Name
    }

    function Save-Download([string]$Uri, [string]$Path) {
        # Invoke-WebRequest on Windows PowerShell 5.1 waits up to 5 minutes on a stalled body read.
        # Fail fast on a stall (30 s without bytes, not a cap on total time) and retry a few times,
        # since a server that is redeploying can stall or refuse for a moment.
        $attempts = 3
        for ($attempt = 1; ; $attempt++) {
            try {
                $request = [Net.HttpWebRequest]::Create($Uri)
                $request.Timeout = 30000
                $request.ReadWriteTimeout = 30000
                $response = $request.GetResponse()
                try {
                    $source = $response.GetResponseStream()
                    $target = [IO.File]::Create($Path)
                    try { $source.CopyTo($target) } finally { $target.Dispose(); $source.Dispose() }
                } finally {
                    $response.Dispose()
                }
                return
            } catch {
                $status = $null
                $webError = $_.Exception.GetBaseException()
                if ($webError -is [Net.WebException] -and $null -ne $webError.Response) {
                    $status = [int]$webError.Response.StatusCode
                }
                # A 4xx answer will not change on retry.
                if ($attempt -ge $attempts -or ($null -ne $status -and $status -ge 400 -and $status -lt 500)) {
                    throw "Download of $Uri failed: $($webError.Message)"
                }
                Write-Warn "download attempt $attempt failed ($($webError.Message)); retrying"
                Remove-Item -LiteralPath $Path -Force -ErrorAction SilentlyContinue
                Start-Sleep -Seconds (2 * $attempt)
            }
        }
    }

    function Confirm-Choice([string]$Question) {
        $answer = Read-Host "$Question [y/N]"
        return ($answer -match '^(y|yes)$')
    }

    function Install-Plugin {
        if ($NoPlugin) { Write-Note 'Plugin: skipped (-NoPlugin).'; return 'skipped' }
        if (-not $RepositoryUrl) {
            Write-Note 'Plugin: skipped, this server does not set APP_REPOSITORY_URL. Install it by hand (docs/AGENT.md).'
            return 'skipped (no repository configured)'
        }
        # An application only: an npm install also ships claude.ps1, which the execution policy may block.
        $claude = Get-Command claude -CommandType Application -ErrorAction SilentlyContinue | Select-Object -First 1
        if (-not $claude) {
            Write-Warn 'Plugin: skipped, "claude" is not on PATH. Install Claude Code and run this script again.'
            return 'skipped (Claude Code not found)'
        }

        Write-Step 'Installing the Maiordomus plugin into Claude Code'
        & $claude.Source plugin marketplace add $RepositoryUrl
        if ($LASTEXITCODE -ne 0) {
            # Already added on an earlier run: refresh it instead.
            & $claude.Source plugin marketplace update maiordomus
        }
        # install succeeds without upgrading an already-installed plugin, so update always follows
        # (a no-op when it is current).
        & $claude.Source plugin install maiordomus@maiordomus
        & $claude.Source plugin update maiordomus@maiordomus
        if ($LASTEXITCODE -ne 0) {
            Write-Warn 'Plugin: Claude Code reported an error; see the output above.'
            return 'failed'
        }
        return 'installed'
    }

    function Install-Agent {
        Assert-ServerUrl
        Write-Step "Installing the Maiordomus agent from $ServerUrl"

        # Windows PowerShell 5.1 may default to TLS 1.0/1.1, which servers refuse.
        [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor [Net.SecurityProtocolType]::Tls12

        try {
            $manifest = Invoke-RestMethod -UseBasicParsing -Uri "$ServerUrl/downloads/agent.json"
        } catch {
            throw "This server publishes no Windows agent build ($ServerUrl/downloads/agent.json: $($_.Exception.Message)). Ask its administrator, or build the agent from source (docs/AGENT.md)."
        }

        # The manifest decides a file name and a hash: accept only the expected shapes, so it can
        # neither point outside /downloads nor skip the hash check.
        $file = [string](Get-Field $manifest 'file')
        $expectedHash = [string](Get-Field $manifest 'sha256')
        if ($file -notmatch '^maiordomus-agent-[0-9A-Za-z.+-]+-win-x64\.zip$' -or $expectedHash -notmatch '^[0-9a-fA-F]{64}$') {
            throw "$ServerUrl/downloads/agent.json is malformed."
        }
        Write-Note "Version $(Get-Field $manifest 'version')"

        $temp = Join-Path ([IO.Path]::GetTempPath()) ("maiordomus-agent-" + [Guid]::NewGuid().ToString('N'))
        New-Item -ItemType Directory -Path $temp | Out-Null
        try {
            $zip = Join-Path $temp $file
            Save-Download "$ServerUrl/downloads/$file" $zip
            $actualHash = (Get-FileHash -LiteralPath $zip -Algorithm SHA256).Hash
            if ($actualHash -ne $expectedHash.ToUpperInvariant()) {
                throw "SHA-256 mismatch for $file (expected $expectedHash, got $actualHash). Nothing was installed."
            }
            Write-Note 'SHA-256 verified'

            $extracted = Join-Path $temp 'extracted'
            Expand-Archive -LiteralPath $zip -DestinationPath $extracted
            if (-not (Test-Path -LiteralPath (Join-Path $extracted "$AgentName.exe"))) {
                throw "$file does not contain $AgentName.exe."
            }

            Stop-Agent
            New-Item -ItemType Directory -Path $InstallDir -Force | Out-Null
            # Windows may hold the stopped agent's executable open for a moment after the process exits.
            for ($attempt = 1; ; $attempt++) {
                try {
                    Copy-Item -Path (Join-Path $extracted '*') -Destination $InstallDir -Recurse -Force -ErrorAction Stop
                    break
                } catch [System.IO.IOException] {
                    if ($attempt -ge 10) { throw }
                    Start-Sleep -Seconds 1
                }
            }
            Write-Note "Installed in $InstallDir"
        } finally {
            Remove-Item -LiteralPath $temp -Recurse -Force -ErrorAction SilentlyContinue
        }

        # @() keeps a one-entry PATH an array: PowerShell unrolls single-element arrays returned by functions.
        $entries = @(Get-UserPathEntries)
        if (-not ($entries | Where-Object { Test-SamePath $_ $InstallDir })) {
            Set-UserPathEntries ($entries + $InstallDir)
            Write-Note 'Added to your user PATH (open a new terminal to use maiordomus-agent)'
        }
        if (-not (($env:Path -split ';') | Where-Object { $_ -and (Test-SamePath $_ $InstallDir) })) {
            $env:Path = "$env:Path;$InstallDir"
        }

        Write-Step 'Configuring the agent'
        Invoke-Agent @('config', 'set', 'serverUrl', $ServerUrl)
        $config = Read-AgentConfig

        if ($Token) {
            Invoke-Agent @('config', 'set', 'token', $Token.Trim())
        } elseif (-not (Get-ConfigValue $config 'token')) {
            $secure = Read-Host 'Paste your personal access token (mdt_..., input hidden; Enter to skip)' -AsSecureString
            $bstr = [Runtime.InteropServices.Marshal]::SecureStringToBSTR($secure)
            try {
                $plain = [Runtime.InteropServices.Marshal]::PtrToStringBSTR($bstr)
                if ($plain) {
                    # The agent's own config command is the only place the token is written.
                    Invoke-Agent @('config', 'set', 'token', $plain.Trim())
                } else {
                    Write-Warn 'No token set. Later: maiordomus-agent config set token <token>'
                }
            } finally {
                [Runtime.InteropServices.Marshal]::ZeroFreeBSTR($bstr)
                $plain = $null
            }
        } else {
            Write-Note 'token: kept'
        }

        $workDir = $WorkingDirectory
        if (-not $workDir) { $workDir = Get-ConfigValue $config 'workingDirectory' }
        if (-not $workDir) { $workDir = $DefaultWorkingDirectory }
        New-Item -ItemType Directory -Path $workDir -Force | Out-Null
        Invoke-Agent @('config', 'set', 'workingDirectory', $workDir)

        Write-Step 'Checking the setup (maiordomus-agent doctor)'
        & $ExePath doctor
        $healthy = ($LASTEXITCODE -eq 0)
        if (-not $healthy) { Write-Warn 'doctor reported problems; fix them and run: maiordomus-agent doctor' }

        $autostart = 'skipped (-NoAutostart)'
        if (-not $NoAutostart) {
            # conhost --headless runs a console program with no window at all; it ships with
            # Windows 10 1809 (build 17763) and later.
            if ([Environment]::OSVersion.Version.Build -lt 17763) {
                Write-Warn 'Autostart needs Windows 10 1809 or later; start the agent with: maiordomus-agent run'
                $autostart = 'unavailable on this Windows version'
            } else {
                $command = "conhost.exe --headless `"$ExePath`" run"
                New-Item -Path $RunKey -Force | Out-Null
                Set-ItemProperty -Path $RunKey -Name $RunValueName -Value $command
                $autostart = 'at logon'
                if (Get-ConfigValue (Read-AgentConfig) 'token') {
                    Start-Process -FilePath 'conhost.exe' -ArgumentList @('--headless', "`"$ExePath`"", 'run') -WorkingDirectory $InstallDir -WindowStyle Hidden
                    $autostart = 'at logon, started now'
                } else {
                    Write-Warn 'Not started now: no token configured yet.'
                }
            }
        }

        $plugin = Install-Plugin

        Write-Host ''
        Write-Host 'Maiordomus agent installed.' -ForegroundColor Green
        Write-Note "Executable:  $ExePath"
        Write-Note "Server:      $ServerUrl"
        Write-Note "Working dir: $workDir"
        Write-Note "Autostart:   $autostart"
        Write-Note "Plugin:      $plugin"
        if (-not $healthy) { Write-Note 'Doctor:      problems found (see above)' }
        Write-Note 'Run this command again to update; add -Uninstall to remove.'
    }

    function Uninstall-Agent {
        Write-Step 'Removing the Maiordomus agent'
        $config = $null
        if (Test-Path -LiteralPath $ExePath) { $config = Read-AgentConfig }

        Stop-Agent
        if (Get-ItemProperty -Path $RunKey -Name $RunValueName -ErrorAction SilentlyContinue) {
            Remove-ItemProperty -Path $RunKey -Name $RunValueName
            Write-Note 'Removed the logon entry'
        }

        # @() keeps a one-entry PATH an array: PowerShell unrolls single-element arrays returned by functions.
        $entries = @(Get-UserPathEntries)
        $kept = @($entries | Where-Object { -not (Test-SamePath $_ $InstallDir) })
        if ($kept.Count -ne $entries.Count) {
            Set-UserPathEntries $kept
            Write-Note 'Removed from your user PATH'
        }

        if (Test-Path -LiteralPath $InstallDir) {
            Remove-Item -LiteralPath $InstallDir -Recurse -Force
            Write-Note "Removed $InstallDir"
        }

        if ($null -ne $config) {
            $configDir = Split-Path -Parent $config.Path
            if (Confirm-Choice "Also delete the agent configuration and your token ($configDir)?") {
                Remove-Item -LiteralPath $configDir -Recurse -Force
                Write-Note "Removed $configDir"
            } else {
                Write-Note "Kept $configDir (revoke the token in the panel if you no longer use it)"
            }

            $workDir = Get-ConfigValue $config 'workingDirectory'
            if ($workDir -and (Test-Path -LiteralPath $workDir)) {
                if (Confirm-Choice "Also delete the working directory ($workDir) and everything in it?") {
                    Remove-Item -LiteralPath $workDir -Recurse -Force
                    Write-Note "Removed $workDir"
                } else {
                    Write-Note "Kept $workDir"
                }
            }
        }

        Write-Host 'Maiordomus agent removed.' -ForegroundColor Green
    }

    if ($Uninstall) { Uninstall-Agent } else { Install-Agent }
} -Token $Token -WorkingDirectory $WorkingDirectory -NoAutostart ([bool]$NoAutostart) -NoPlugin ([bool]$NoPlugin) -Uninstall ([bool]$Uninstall)
