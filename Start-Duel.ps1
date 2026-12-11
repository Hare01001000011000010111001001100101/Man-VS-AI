#requires -Version 5.1
param(
    [ValidateSet('IRONCLAD','SILENT','REGENT','NECROBINDER','DEFECT','FOOL')]
    [string]$Character = 'IRONCLAD',
    [ValidateRange(0,10)][int]$Ascension = 0,
    [ValidatePattern('^[A-Z0-9]{1,12}$')][string]$Seed,
    [string]$GamePath,
    [string]$AdvisorPath,
    [string]$ModelsPath,
    [string]$PythonPath,
    [switch]$HeadlessSmoke,
    [switch]$WindowCheck,
    [switch]$PrepareOnly,
    [switch]$WarmNative,
    [ValidateSet('watch')][string]$DeathReplay,
    [string]$NativeMatch,
    [string]$RuntimeRoot,
    [long]$ParentWindow,
    [int]$HostProcessId,
    [ValidatePattern('^[a-z]{3}$')][string]$GameLanguage
)

$ErrorActionPreference = 'Stop'
$utf8 = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = $utf8
function New-Seed {
    $alphabet = 'ABCDEFGHJKLMNPQRSTUVWXYZ23456789'
    $bytes = [byte[]]::new(10)
    $rng = [Security.Cryptography.RandomNumberGenerator]::Create()
    try { $rng.GetBytes($bytes) } finally { $rng.Dispose() }
    -join ($bytes | ForEach-Object { $alphabet[$_ -band 31] })
}
function Read-Json($Path) {
    Convert-JsonToMap (Get-Content -LiteralPath $Path -Raw)
}
function Convert-JsonToMap($Json) {
    $object = $Json | ConvertFrom-Json
    $values = @{}
    foreach ($property in $object.PSObject.Properties) { $values[$property.Name] = $property.Value }
    $values
}
function Write-Text($Path, $Value) {
    [IO.File]::WriteAllText($Path, $Value, $utf8)
}
function Set-Json($Path, $Data) {
    Write-Text $Path ($Data | ConvertTo-Json -Depth 20)
}
function Join-Arguments([string[]]$Values) {
    ($Values | ForEach-Object { '"' + ($_ -replace '(\\*)"', '$1$1\"' -replace '(\\+)$', '$1$1') + '"' }) -join ' '
}
function Expand-BundledAi($Archive, $Destination, [string[]]$Required) {
    if (Test-Path -LiteralPath (Join-Path $Destination 'ready') -PathType Leaf) { return $Destination }
    if (!(Test-Path -LiteralPath $Archive -PathType Leaf)) { throw "내장 AI 파일을 찾을 수 없습니다. $Archive" }
    Add-Type -AssemblyName System.IO.Compression.FileSystem
    $parent = (Resolve-Path -LiteralPath (Split-Path $Destination)).Path
    $staging = Join-Path $parent ((Split-Path $Destination -Leaf) + '-' + [Guid]::NewGuid().ToString('N'))
    New-Item -Path $staging -ItemType Directory | Out-Null
    try {
        Write-Host "내장 AI 실행 파일을 준비하는 중… $(Split-Path $Archive -Leaf)"
        [IO.Compression.ZipFile]::ExtractToDirectory($Archive, $staging)
        foreach ($file in $Required) {
            if (!(Test-Path -LiteralPath (Join-Path $staging $file) -PathType Leaf)) {
                throw "내장 AI 파일이 손상되었습니다. $file"
            }
        }
        Write-Text (Join-Path $staging 'ready') '1'
        [IO.Directory]::Move($staging, $Destination)
    } finally {
        if (Test-Path -LiteralPath $staging) {
            $target = (Resolve-Path -LiteralPath $staging).Path
            if ((Split-Path $target) -eq $parent) {
                Remove-Item -LiteralPath $target -Recurse -Force
            }
        }
    }
    $Destination
}
function Get-BundledAi {
    $archive = Join-Path $PSScriptRoot 'SpireDuel.AI-v1.zip'
    if (!(Test-Path -LiteralPath $archive -PathType Leaf)) {
        $archive = Join-Path $PSScriptRoot 'build\SpireDuel.AI-v1.zip'
    }
    Expand-BundledAi $archive (Join-Path $RuntimeRoot 'engine-v1') @(
        'python\python.exe', 'advisor\SpireAdvisor.dll', 'advisor\server\advisor_server.py'
    )
}
function Get-BundledAdvisor($Engine) {
    if ($release.version -ne 'v0.115.0') { return (Join-Path $Engine 'advisor') }
    Expand-BundledAi (Join-Path $assets 'SpireAdvisor-v1.9.0.zip') (Join-Path $Engine 'advisor-v1.9.0') @(
        'SpireAdvisor.dll', 'SpireAdvisor.json', 'server\advisor_server.py', 'vocab\vocab.json'
    )
}
function Copy-Tree($From, $To, [switch]$GameFiles, [switch]$ModConfig) {
    $options = @('/E','/R:1','/W:1','/NFL','/NDL','/NJH','/NJS','/NP','/XJ')
    if ($GameFiles) { $options += @('/XD','mods') }
    if ($ModConfig) { $options += @('/XD','scratch','logs') }
    robocopy.exe $From $To @options | Out-Host
    if ($LASTEXITCODE -ge 8) { throw "파일 복사 실패 ($LASTEXITCODE) $From" }
}
function Clear-CompanionMods {
    if (!(Test-Path -LiteralPath $companionDirectory)) { return }
    $directory = Get-Item -LiteralPath $companionDirectory
    if ($directory.FullName -ne (Join-Path (Join-Path $duelGame 'mods') 'SpireDuel-companions') -or
        ($directory.Attributes -band [IO.FileAttributes]::ReparsePoint)) {
        throw 'AI 동반 모드 폴더의 경로를 확인할 수 없습니다.'
    }
    Remove-Item -LiteralPath $directory.FullName -Recurse -Force
}
function Stop-LaunchedProcess($Process) {
    if ($null -eq $Process -or $Process.HasExited) { return }
    if ($Process.CloseMainWindow() -and $Process.WaitForExit(3500)) { return }
    $Process.Kill()
    $Process.WaitForExit(3500) | Out-Null
}
function Start-LocalGame($Side, $ProfileId, $ParentWindow) {
    $sideDir = Join-Path $session $Side
    $roaming = Join-Path $sideDir 'roaming'
    $local = Join-Path $sideDir 'local'
    $profile = Join-Path $roaming "SlayTheSpire2\default\$ProfileId"
    $saves = Join-Path $profile 'modded\profile1\saves'
    New-Item -ItemType Directory -Path $saves, $local -Force | Out-Null
    Set-Json (Join-Path $profile 'profile.save') @{ last_profile_id = 1; schema_version = 2 }
    Set-Json (Join-Path $profile 'modded\profile.save') @{ last_profile_id = 1; schema_version = 2 }

    $settings = Read-Json (Join-Path $assets 'settings.save')
    if ($GameLanguage) { $settings.language = $GameLanguage }
    $useAdvisor = $Side -eq 'ai' -or $HeadlessSmoke
    $modList = @(
        @{ id = 'SpireDuel'; is_enabled = $true; source = 'mods_directory' }
        @{ id = 'SpireAdvisor'; is_enabled = $useAdvisor; source = 'mods_directory' }
    )
    if ($Side -eq 'ai' -and $workerProfile) {
        $modList += @($workerProfile.Mods | ForEach-Object {
            @{ id = $_.Id; is_enabled = $true; source = 'mods_directory' }
        })
    }
    $settings.mod_settings = @{ mods_enabled = $true; mod_list = $modList }
    $settings.skip_intro_logo = $true
    $settings.limit_fps_in_background = $false
    $settings.window_position = @{ X = 24; Y = 42 }
    if ($Side -eq 'ai') {
        $settings.volume_master = 0
        $settings.volume_sfx = 0
        $settings.volume_bgm = 0
        $settings.volume_ambience = 0
    } else {
        $settings.window_size = @{ X = 1280; Y = 720 }
        if ($verifyNative) { $settings.fullscreen = $true }
    }
    Set-Json (Join-Path $profile 'settings.save') $settings
    $prefs = Read-Json (Join-Path $assets 'prefs.save')
    $prefs.upload_data = $false
    if ($Side -eq 'ai' -and $workerProfile) {
        $progressPath = Join-Path $saves 'progress.save'
        if (!(Test-Path -LiteralPath $progressPath) -and !(Test-Path -LiteralPath ($progressPath + '.backup'))) {
            Write-Text $progressPath $workerProfile.Progress
        }
        $prefs = Convert-JsonToMap $workerProfile.Preferences
        $prefs.upload_data = $false
        $legacyConfig = $workerProfile.LegacyConfigPath
        if ($legacyConfig -and (Test-Path -LiteralPath $legacyConfig -PathType Container)) {
            Copy-Tree $legacyConfig (Join-Path $roaming 'SlayTheSpire2\mod_configs')
        }
        $accountConfig = $workerProfile.AccountConfigPath
        if ($accountConfig -and (Test-Path -LiteralPath $accountConfig -PathType Container)) {
            Copy-Tree $accountConfig (Join-Path $profile 'mod_data') -ModConfig
        }
    }
    if ($HeadlessSmoke) { $prefs.fast_mode = 'instant' }
    Set-Json (Join-Path $saves 'prefs.save') $prefs

    $info = [Diagnostics.ProcessStartInfo]::new()
    $info.FileName = $gameExe
    $info.WorkingDirectory = $duelGame
    $info.UseShellExecute = $false
    $info.RedirectStandardOutput = $true
    $info.RedirectStandardError = $true
    $info.EnvironmentVariables['APPDATA'] = $roaming
    $info.EnvironmentVariables['LOCALAPPDATA'] = $local
    $info.EnvironmentVariables['SPIRE_ADVISOR_LOG_DIR'] = $sideDir
    if ($verifyNative -and $Side -eq 'human') {
        $info.EnvironmentVariables['STS2_DUEL_NATIVE_CHECK'] = $session
    } else {
        $info.EnvironmentVariables['STS2_DUEL_DIR'] = $session
        $info.EnvironmentVariables['STS2_DUEL_SIDE'] = $Side
    }
    $info.EnvironmentVariables['STS2_DUEL_CHARACTER'] = $Character
    $info.EnvironmentVariables['STS2_DUEL_ASCENSION'] = [string]$Ascension
    $info.EnvironmentVariables['STS2_DUEL_SEED'] = $Seed
    if ($DeathReplay) { $info.EnvironmentVariables['STS2_DUEL_REPLAY_ROLE'] = $DeathReplay }
    $gameArgs = @('--force-steam=off', "--clientId=$ProfileId", '--log-file', (Join-Path $sideDir 'game.log'))
    if ($verifyNative -and $Side -eq 'human') { $gameArgs += '--fullscreen' } else { $gameArgs += '--windowed' }
    if ($Side -eq 'ai' -and !$HeadlessSmoke) { $gameArgs += @('--audio-driver', 'Dummy') }
    if ($HeadlessSmoke) {
        $gameArgs += '--headless'
        $info.EnvironmentVariables['STS2_DUEL_SMOKE'] = '1'
    } elseif ($Side -eq 'ai') {
        $gameArgs += @('--wid', [string]$ParentWindow, '--resolution', '640x360')
        if ($NativeMatch) {
            # The Windows engine initially uses an owned popup. Keep it outside the
            # desktop until the mod has attached it as a child of the hidden host.
            $gameArgs += @('--position', '-4096,-4096')
            if ($captureTuningEnabled) { $gameArgs += @('--rendering-driver', 'vulkan') }
            $info.EnvironmentVariables['STS2_DUEL_CAPTURE'] = '1'
            if ($WarmNative) { $info.EnvironmentVariables['STS2_DUEL_WARM'] = '1' }
            $info.WindowStyle = [Diagnostics.ProcessWindowStyle]::Hidden
        }
    }
    $info.Arguments = Join-Arguments $gameArgs
    $process = [Diagnostics.Process]::Start($info)
    $process.BeginOutputReadLine()
    $process.BeginErrorReadLine()
    $process
}

if (!$GamePath) {
    $GamePath = Join-Path ${env:ProgramFiles(x86)} 'Steam\steamapps\common\Slay the Spire 2'
    if (!(Test-Path -LiteralPath (Join-Path $GamePath 'SlayTheSpire2.exe'))) {
        $steam = (Get-ItemProperty 'HKCU:\Software\Valve\Steam' -ErrorAction SilentlyContinue).SteamPath
        if ($steam) { $GamePath = Join-Path $steam 'steamapps\common\Slay the Spire 2' }
    }
}
$GamePath = (Resolve-Path -LiteralPath $GamePath).Path
$release = Get-Content -LiteralPath (Join-Path $GamePath 'release_info.json') -Raw | ConvertFrom-Json
$supportedBuilds = @{ 'v0.114.0' = 'a7b9a9c0'; 'v0.115.0' = '5b7e59a8' }
if (!$supportedBuilds.ContainsKey([string]$release.version) -or $supportedBuilds[$release.version] -ne $release.commit) {
    throw "이 빌드는 슬레이 더 스파이어 2 v0.114.0 및 v0.115.0에서 실행됩니다. 감지된 버전은 $($release.version)입니다."
}
if (!$Seed) { $Seed = New-Seed }
$Seed = $Seed.ToUpperInvariant()

$assets = Join-Path $PSScriptRoot 'assets'
$verifyNative = $WindowCheck -and !$NativeMatch -and !$PrepareOnly
if (!$RuntimeRoot) {
    $RuntimeRoot = if ($verifyNative) { Join-Path $PSScriptRoot 'runtime\verification' } else { Join-Path $env:LOCALAPPDATA 'SpireDuel\runtime' }
}
$RuntimeRoot = [IO.Path]::GetFullPath($RuntimeRoot)
$duelGame = Join-Path $RuntimeRoot 'game'
$gameExe = Join-Path $duelGame 'SlayTheSpire2.exe'
$advisor = Join-Path $duelGame 'mods\SpireAdvisor'
$duelModDir = Join-Path $duelGame 'mods\SpireDuel'
$companionDirectory = Join-Path $duelGame 'mods\SpireDuel-companions'
$ownsCompanionDirectory = $false
$workerProfile = $null
$installed = Test-Path -LiteralPath (Join-Path $PSScriptRoot 'SpireDuel.dll') -PathType Leaf
$build = if ($installed) { Join-Path $PSScriptRoot 'SpireDuel.dll' } else { Join-Path $PSScriptRoot 'build\SpireDuel.dll' }
$runtime = Split-Path $duelGame
New-Item -ItemType Directory -Path $runtime -Force | Out-Null
$lock = $null
$human = $null
$opponent = $null
$server = $null
$captureOverrideOwned = $false
$captureTuningEnabled = $false
$captureOverride = Join-Path $duelGame 'override.cfg'
$captureTuning = @'
[rendering]
rendering_device/staging_buffer/block_size_kb=4096
rendering_device/staging_buffer/texture_download_region_size_px=1024
'@
try {
    if ($NativeMatch) { $human = Get-Process -Id $HostProcessId }
    $lockName = if ($verifyNative) { 'native-check.lock' } else { 'launcher.lock' }
    $lockPath = Join-Path $runtime $lockName
    $lockDeadline = (Get-Date).AddSeconds(150)
    while ($null -eq $lock) {
        if ($NativeMatch -and ($human.HasExited -or (Test-Path -LiteralPath (Join-Path $NativeMatch 'cancel')))) { return }
        try { $lock = [IO.File]::Open($lockPath, 'OpenOrCreate', 'ReadWrite', 'None') }
        catch [IO.IOException] {
            if ($PrepareOnly) { return }
            if (!$NativeMatch -or (Get-Date) -ge $lockDeadline) { throw '이 폴더에서 대결 모드가 이미 실행 중입니다.' }
            Start-Sleep -Milliseconds 250
        }
    }
    $existing = Get-Process SlayTheSpire2 -ErrorAction SilentlyContinue | Where-Object { $_.Path -eq $gameExe -and $_.Id -ne $HostProcessId }
    if ($existing) { throw '이 폴더의 대결 게임을 닫고 다시 실행하세요.' }
    $bootFile = Join-Path $runtime 'prepared'
    if (!(Test-Path -LiteralPath $bootFile) -or !(Test-Path -LiteralPath $gameExe) -or
        (Get-Content -LiteralPath $bootFile -Raw).Trim() -ne $release.commit) {
        Write-Host '첫 실행용 게임 사본을 준비하는 중…'
        Copy-Tree $GamePath $duelGame -GameFiles
        Set-Content -LiteralPath $bootFile -Value $release.commit
    }
    if ($PrepareOnly) {
        $null = Get-BundledAdvisor (Get-BundledAi)
        Write-Host '첫 실행용 파일 준비 완료'
        return
    }
    if (!(Test-Path -LiteralPath $build)) { & (Join-Path $PSScriptRoot 'Build.ps1') -GamePath $GamePath }
    New-Item -ItemType Directory -Path $duelModDir -Force | Out-Null
    if (!$NativeMatch -or $PSScriptRoot -ne $duelModDir) {
        $manifest = if ($installed) { Join-Path $PSScriptRoot 'SpireDuel.json' } else { Join-Path $assets 'SpireDuel.json' }
        Copy-Item -LiteralPath $build, $manifest -Destination $duelModDir -Force
    }

    if ($verifyNative) {
        $session = Join-Path $runtime ('matches\native-check-' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
        New-Item -ItemType Directory -Path $session -Force | Out-Null
        Write-Text (Join-Path $runtime 'last-match.txt') $session
        & (Join-Path $PSScriptRoot 'Install-Mod.ps1') -GamePath $duelGame -RuntimeRoot $runtime -SkipBuild
        $human = Start-LocalGame 'human' 190901 0
        $log = Join-Path $session 'human\game.log'
        $limit = (Get-Date).AddSeconds(180)
        while (!$human.WaitForExit(300) -and (Get-Date) -lt $limit) {
            if ((Test-Path -LiteralPath $log) -and (Select-String -LiteralPath $log -SimpleMatch '[SpireDuel] Native menu, shared seed, spectator, and save isolation verified' -Quiet)) {
                Write-Host "게임 메뉴에서 AI 대결 시작 및 복귀, 공통 시드와 관전창 확인. 로그 $session"
                return
            }
            if ((Test-Path -LiteralPath $log) -and (Select-String -LiteralPath $log -SimpleMatch '[SpireDuel] Native check failed' -Quiet)) { break }
        }
        throw "인게임 대결 검증 실패. 로그 $session"
    }

    if (!$AdvisorPath -or !$ModelsPath -or !$PythonPath) {
        $engine = Get-BundledAi
        if (!$AdvisorPath) { $AdvisorPath = Get-BundledAdvisor $engine }
        if (!$ModelsPath) { $ModelsPath = Join-Path $engine 'models' }
        if (!$PythonPath) { $PythonPath = Join-Path $engine 'python\python.exe' }
    }
    if ($NativeMatch -and ($human.HasExited -or (Test-Path -LiteralPath (Join-Path $NativeMatch 'cancel')))) { return }
    foreach ($path in $PythonPath, (Join-Path $AdvisorPath 'SpireAdvisor.dll'),
        (Join-Path $AdvisorPath 'server\advisor_server.py'), (Join-Path $AdvisorPath 'vocab\vocab.json')) {
        if (!(Test-Path -LiteralPath $path -PathType Leaf)) { throw "내장 AI 실행 파일을 찾을 수 없습니다. $path" }
    }
    if (!$WarmNative -and !(Get-ChildItem -LiteralPath $ModelsPath -Filter "$Character-*.pt" -File -ErrorAction SilentlyContinue)) {
        throw "$Character 모델 파일이 필요합니다. $ModelsPath"
    }
    if ((Resolve-Path -LiteralPath $AdvisorPath).Path -ne $advisor) { Copy-Tree $AdvisorPath $advisor }
    $advisorManifest = Read-Json (Join-Path $advisor 'SpireAdvisor.json')
    Write-Host "AI 실행 파일 · SpireAdvisor $($advisorManifest.version)"
    $portPicker = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
    $portPicker.Start()
    $port = $portPicker.LocalEndpoint.Port
    $portPicker.Stop()
    $config = Read-Json (Join-Path $assets 'advisor-config.json')
    $config.server_port = $port
    $config.models_dir = $ModelsPath
    $config.autoplay_character = $Character
    $config.autoplay_ascension = $Ascension
    $config.autoplay_auto_restart = $false
    $config.autoplay_hover_clear_ms = 0
    $config.start_visible = $false
    $config.highlight_enabled = $false
    $config.show_topbar_winrate = $false
    $config.assist_click_enabled = $false
    $config.log_decisions = [bool]$HeadlessSmoke
    $timingPath = if ($NativeMatch) { Join-Path $NativeMatch 'ai-timing.json' } else { $null }
    if ($timingPath -and (Test-Path -LiteralPath $timingPath)) {
        $timing = Read-Json $timingPath
        foreach ($key in $timing.Keys) {
            if ($key -like 'autoplay_delay_*' -and $config.ContainsKey($key)) { $config[$key] = [int]$timing[$key] }
        }
    }
    if ($HeadlessSmoke) {
        foreach ($key in @($config.Keys) -like 'autoplay_delay_*') { $config[$key] = 70 }
    }
    Set-Json (Join-Path $advisor 'SpireAdvisor.config.json') $config
    $session = if ($NativeMatch) { $NativeMatch } else {
        Join-Path $runtime ('matches\' + (Get-Date -Format 'yyyyMMdd-HHmmss-fff'))
    }
    New-Item -ItemType Directory -Path $session -Force | Out-Null
    Clear-CompanionMods
    $workerProfilePath = Join-Path $session 'player-profile.json'
    if ($NativeMatch -and (Test-Path -LiteralPath $workerProfilePath)) {
        $workerProfile = Get-Content -LiteralPath $workerProfilePath -Raw -Encoding UTF8 | ConvertFrom-Json
        if ($workerProfile.Mods.Count -gt 0) {
            New-Item -ItemType Directory -Path $companionDirectory | Out-Null
            $ownsCompanionDirectory = $true
            $index = 0
            foreach ($mod in $workerProfile.Mods) {
                $destination = Join-Path $companionDirectory ([string]$index++)
                New-Item -ItemType Directory -Path $destination | Out-Null
                if ($null -eq $mod.Files) {
                    Copy-Tree $mod.Path $destination
                } else {
                    foreach ($name in $mod.Files) {
                        if ([IO.Path]::GetFileName($name) -ne $name) { continue }
                        $file = Join-Path $mod.Path $name
                        if (Test-Path -LiteralPath $file -PathType Leaf) { Copy-Item -LiteralPath $file -Destination $destination }
                    }
                }
            }
        }
    }
    Write-Text (Join-Path $runtime 'last-match.txt') $session
    $matchSettings = Join-Path $session 'match.json'
    if ($DeathReplay) {
        Write-Host "사망 층 재도전 · $DeathReplay"
    } elseif (!$WarmNative) {
        Set-Json $matchSettings @{ character = $Character; ascension = $Ascension; seed = $Seed }
        Write-Host "AI 대결 · $Character · 승천 $Ascension · 공통 시드 $Seed"
    }
    Write-Host "로그 $session"

    if (!$NativeMatch) { $human = Start-LocalGame 'human' 190901 0 }
    $parentHandle = $ParentWindow
    if (!$NativeMatch -and !$HeadlessSmoke) {
        $humanReady = Join-Path $session 'human.json'
        $limit = (Get-Date).AddSeconds(100)
        do {
            Start-Sleep -Milliseconds 250
            $human.Refresh()
            $parentHandle = $human.MainWindowHandle.ToInt64()
        } until (($parentHandle -ne 0 -and (Test-Path -LiteralPath $humanReady)) -or $human.HasExited -or (Get-Date) -ge $limit)
        if ($parentHandle -eq 0 -or !(Test-Path -LiteralPath $humanReady)) {
            throw '플레이어 게임 창을 열지 못했습니다. human\game.log를 확인하세요.'
        }
    }
    if ($NativeMatch) {
        if (!(Test-Path -LiteralPath $captureOverride)) {
            $overrideFile = [IO.File]::Open($captureOverride, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
            $captureOverrideOwned = $true
            $bytes = $utf8.GetBytes($captureTuning)
            try { $overrideFile.Write($bytes, 0, $bytes.Length) }
            finally { $overrideFile.Dispose() }
        }
        $existingTuning = [IO.File]::ReadAllText($captureOverride).Trim().Replace("`r`n", "`n")
        $captureTuningEnabled = $existingTuning -eq $captureTuning.Trim().Replace("`r`n", "`n")
    }
    $opponent = Start-LocalGame 'ai' 190902 $parentHandle

    $stderr = Join-Path $session 'server.log'
    $serverArgs = @('-B', '-X', 'utf8', (Join-Path $advisor 'server\advisor_server.py'),
        '--models-dir', $ModelsPath, '--vocab-dir', (Join-Path $advisor 'vocab'),
        '--host', '127.0.0.1', '--port', "$port", '--device', 'cpu', '--parent-pid', "$($opponent.Id)")
    $server = Start-Process -FilePath $PythonPath -ArgumentList (Join-Arguments $serverArgs) -WorkingDirectory $advisor -WindowStyle Hidden -RedirectStandardOutput (Join-Path $session 'server-stdout.log') -RedirectStandardError $stderr -PassThru

    $limit = (Get-Date).AddSeconds(110)
    $aiReady = Join-Path $session 'ai.json'
    while (!(Select-String -LiteralPath $stderr -SimpleMatch '[SA_STAGE] READY' -Quiet) -or
        ($WarmNative -and !(Test-Path -LiteralPath $aiReady))) {
        if ($NativeMatch -and (Test-Path -LiteralPath (Join-Path $session 'cancel'))) { return }
        if ($server.HasExited -or $human.HasExited -or $opponent.HasExited -or (Get-Date) -ge $limit) {
            throw 'AI 또는 게임 시작에 실패했습니다. 대결 폴더의 server.log와 game.log를 확인하세요.'
        }
        Start-Sleep -Milliseconds 300
    }
    if ($WarmNative) {
        Write-Text (Join-Path $session 'warm-ready') ''
        Write-Host 'AI 게임과 추론 서버 예열 완료'
        while (!(Test-Path -LiteralPath $matchSettings -PathType Leaf)) {
            if ($human.HasExited -or (Test-Path -LiteralPath (Join-Path $session 'cancel'))) { return }
            if ($server.HasExited -or $opponent.HasExited) { throw '예열 중 AI 게임이 종료되었습니다.' }
            Start-Sleep -Milliseconds 150
        }
        if ($human.HasExited -or (Test-Path -LiteralPath (Join-Path $session 'cancel'))) { return }
        $selected = Get-Content -LiteralPath $matchSettings -Raw | ConvertFrom-Json
        if (!(Get-ChildItem -LiteralPath $ModelsPath -Filter "$($selected.character)-*.pt" -File -ErrorAction SilentlyContinue)) {
            throw "$($selected.character) 모델 파일이 필요합니다. $ModelsPath"
        }
        Write-Host "AI 대결 · $($selected.character) · 승천 $($selected.ascension) · 공통 시드 $($selected.seed)"
    }
    New-Item -ItemType File -Path (Join-Path $session 'start') | Out-Null
    $limit = (Get-Date).AddSeconds(180)
    $checked = $false
    while (!$human.WaitForExit(400)) {
        if ($NativeMatch -and (Test-Path -LiteralPath (Join-Path $session 'cancel'))) { return }
        if (($opponent.HasExited -or $server.HasExited) -and !(Test-Path -LiteralPath (Join-Path $session 'ai.stopped'))) {
            New-Item -ItemType File -Path (Join-Path $session 'ai.stopped') | Out-Null
            if ($NativeMatch) { return }
        }
        if ($HeadlessSmoke) {
            $smokeLog = Join-Path $session 'human\game.log'
            if ((Test-Path -LiteralPath $smokeLog) -and
                (Select-String -LiteralPath $smokeLog -SimpleMatch '[SpireDuel] Same-seed split verified' -Quiet) -and
                (Select-String -LiteralPath $smokeLog -SimpleMatch '[SpireDuel] Player advanced to floor 3 while AI was on floor' -Quiet) -and
                (Select-String -LiteralPath $smokeLog -SimpleMatch '[SpireDuel] result: Human' -Quiet)) {
                Write-Host '실제 게임에서 같은 시드로 서로 다른 경로 선택, AI보다 먼저 층 이동 및 승패 판정 확인'
                $checked = $true
                break
            }
            if ((Test-Path -LiteralPath $smokeLog) -and (Select-String -LiteralPath $smokeLog -SimpleMatch '[SpireDuel] result: Cancelled' -Quiet)) {
                throw '검증 중 대결이 중단됐습니다. 각 런의 game.log를 확인하세요.'
            }
            if ($opponent.HasExited -or $server.HasExited -or (Get-Date) -ge $limit) {
                throw '실제 게임 자동 검증 실패. 각 런의 game.log를 확인하세요.'
            }
        }
    }
    if ($HeadlessSmoke -and !$checked) { throw '검증 중 플레이어 게임이 종료됐습니다.' }
} finally {
    if ($NativeMatch -and $WarmNative -and $opponent -and !$opponent.HasExited -and
        (Test-Path -LiteralPath (Join-Path $NativeMatch 'cancel'))) {
        [void]$opponent.WaitForExit(3000)
    }
    Stop-LaunchedProcess $opponent
    if ($captureOverrideOwned -and [IO.File]::Exists($captureOverride) -and
        [IO.File]::ReadAllText($captureOverride) -eq $captureTuning) { [IO.File]::Delete($captureOverride) }
    if (!$NativeMatch) { Stop-LaunchedProcess $human }
    Stop-LaunchedProcess $server
    if ($ownsCompanionDirectory) { Clear-CompanionMods }
    if ($null -ne $lock) { $lock.Dispose() }
}
