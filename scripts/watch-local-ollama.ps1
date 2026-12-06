#requires -Version 7.0
[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$LogDirectory,
    [string]$SettingsPath = (Join-Path ([Environment]::GetFolderPath('ApplicationData')) 'LLMAutocorrect\settings.json'),
    [ValidateRange(5, 3600)][int]$IntervalSeconds = 60,
    [ValidateRange(1, 48)][int]$DurationHours = 24,
    [switch]$Once
)

$ErrorActionPreference = 'Stop'
$watchDirectory = (Resolve-Path -LiteralPath $LogDirectory).ProviderPath
$watchLog = Join-Path $watchDirectory 'model-watch.jsonl'
$stopFile = Join-Path $watchDirectory 'stop-watch'
$watchEnd = [datetimeoffset]::UtcNow.AddHours($DurationHours)
$wakeNotBefore = [datetimeoffset]::MinValue

function Write-Observation([string]$event, [System.Collections.IDictionary]$fields = @{}) {
    $entry = [ordered]@{ utc = [datetimeoffset]::UtcNow.ToString('o'); event = $event }
    foreach ($key in $fields.Keys) { $entry[$key] = $fields[$key] }
    Add-Content -LiteralPath $watchLog -Value ($entry | ConvertTo-Json -Compress) -Encoding utf8
}

function Read-WatchProfile {
    $config = Get-Content -LiteralPath $SettingsPath -Raw | ConvertFrom-Json
    $profile = $config.ollamaProvider
    $endpoint = $null
    if ($config.provider -ne 'Ollama' -or $profile.authentication -notin @($null, 'None') -or
        -not [uri]::TryCreate($profile.endpoint, [UriKind]::Absolute, [ref]$endpoint) -or
        $endpoint.Host -notin @('localhost', '127.0.0.1', '[::1]') -or $endpoint.Scheme -notin @('http', 'https') -or
        $endpoint.UserInfo -or $endpoint.Query -or $endpoint.Fragment -or $endpoint.AbsolutePath -ne '/') {
        return $null
    }
    $model = [string]$profile.model
    if ($model -notmatch '^[a-z0-9_.-]+(?:/[a-z0-9_.-]+)*(?::[a-z0-9_.-]+)?$' -or $model -match '[:-]cloud($|:)') {
        return $null
    }
    if (-not $model.Contains(':')) { $model += ':latest' }
    $context = if ($profile.contextLength -gt 0) { [int]$profile.contextLength } else { 4096 }
    [pscustomobject]@{
        Endpoint = $endpoint.GetLeftPart([UriPartial]::Authority)
        Model = $model
        Context = [Math]::Clamp($context, 512, 32768)
        CanWake = ($profile.keepModelLoaded -ne $false -and $config.releaseLocalModelResources -ne $true)
    }
}

function Invoke-WatchRequest([string]$path, [int]$seconds, [hashtable]$body = $null) {
    $timeout = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds($seconds))
    $method = if ($body) { [Net.Http.HttpMethod]::Post } else { [Net.Http.HttpMethod]::Get }
    $request = [Net.Http.HttpRequestMessage]::new($method, ($initialProfile.Endpoint + '/' + $path))
    try {
        if ($body) {
            $request.Content = [Net.Http.StringContent]::new(($body | ConvertTo-Json -Compress -Depth 4), [Text.Encoding]::UTF8, 'application/json')
        }
        $reply = $transport.SendAsync($request, $timeout.Token).GetAwaiter().GetResult()
        try {
            $null = $reply.EnsureSuccessStatusCode()
            return ($reply.Content.ReadAsStringAsync().GetAwaiter().GetResult() | ConvertFrom-Json)
        } finally { $reply.Dispose() }
    } finally { $request.Dispose(); $timeout.Dispose() }
}

function Get-WatchedModels([string]$path) {
    $state = Invoke-WatchRequest $path 5
    if ($null -eq $state -or $state.models -isnot [array]) { throw [IO.InvalidDataException]::new('Invalid Ollama model list.') }
    return $state.models
}

function Select-WatchedModel($models) {
    $models | Where-Object { $_.model -eq $initialProfile.Model -or $_.name -eq $initialProfile.Model } | Select-Object -First 1
}

$initialProfile = Read-WatchProfile
if (-not $initialProfile) { throw 'This test requires an unauthenticated, loopback Ollama profile with a local model.' }
# Refuse to share a log with another watcher and record the start before making requests.
$newLog = [IO.File]::Open($watchLog, [IO.FileMode]::CreateNew, [IO.FileAccess]::Write)
$newLog.Dispose()
$handler = [Net.Http.HttpClientHandler]::new()
$handler.AllowAutoRedirect = $false
$handler.UseProxy = $false
$handler.UseCookies = $false
$transport = [Net.Http.HttpClient]::new($handler)
$transport.MaxResponseContentBufferSize = 4MB
$transport.Timeout = [Threading.Timeout]::InfiniteTimeSpan

function Invoke-WatchProbe([datetimeoffset]$started) {
    try { $profile = Read-WatchProfile }
    catch {
        Write-Observation 'settings_unavailable' @{ failure = $_.Exception.GetBaseException().GetType().Name }
        return $true
    }
    if (-not $profile -or $profile.Endpoint -ne $initialProfile.Endpoint -or $profile.Model -ne $initialProfile.Model) {
        Write-Observation 'profile_changed'
        return $false
    }
    $clock = [Diagnostics.Stopwatch]::StartNew()
    try { $running = @(Get-WatchedModels 'api/ps') }
    catch {
        Write-Observation 'api_unavailable' @{ milliseconds = $clock.ElapsedMilliseconds; failure = $_.Exception.GetBaseException().GetType().Name }
        return $true
    }
    $loaded = Select-WatchedModel $running
    if ($loaded) {
        Write-Observation 'model_loaded' @{ milliseconds = $clock.ElapsedMilliseconds; vram_bytes = $loaded.size_vram; context = $loaded.context_length }
        return $true
    }

    Write-Observation 'model_missing' @{ milliseconds = $clock.ElapsedMilliseconds; other_models_loaded = $running.Count }
    if (-not $profile.CanWake -or $running.Count -gt 0 -or $started -lt $script:wakeNotBefore -or (Test-Path -LiteralPath $stopFile)) {
        Write-Observation 'wake_deferred' @{ keep_loaded = $profile.CanWake; other_models_loaded = $running.Count; cooldown = $started -lt $script:wakeNotBefore }
        return $true
    }

    $script:wakeNotBefore = $started.AddMinutes(5)
    $clock.Restart()
    try {
        $installed = Select-WatchedModel @(Get-WatchedModels 'api/tags')
        if (-not $installed -or $installed.size -le 0 -or $installed.remote_model -or $installed.remote_host) {
            Write-Observation 'wake_deferred_model_not_local'
            return $true
        }
        # Recheck immediately before the load: another client may have loaded a model,
        # or the user may have selected the resource-release toggle during the probes.
        $currentProfile = Read-WatchProfile
        if (-not $currentProfile -or -not $currentProfile.CanWake -or
            $currentProfile.Endpoint -ne $profile.Endpoint -or $currentProfile.Model -ne $profile.Model -or
            @(Get-WatchedModels 'api/ps').Count -gt 0 -or (Test-Path -LiteralPath $stopFile)) {
            Write-Observation 'wake_deferred_after_recheck'
            return $true
        }
        Write-Observation 'wake_requested' @{ context = $currentProfile.Context }
        # Empty generation loads the model but does not send text or perform a spelling check.
        $warm = Invoke-WatchRequest 'api/generate' 110 @{
            model = $currentProfile.Model; keep_alive = -1; stream = $false; options = @{ num_ctx = $currentProfile.Context }
        }
        $ready = Select-WatchedModel @(Get-WatchedModels 'api/ps')
        if ($ready) {
            Write-Observation 'wake_verified' @{ milliseconds = $clock.ElapsedMilliseconds; load_ns = $warm.load_duration; vram_bytes = $ready.size_vram }
        } else {
            Write-Observation 'wake_not_confirmed' @{ milliseconds = $clock.ElapsedMilliseconds }
        }
    } catch {
        Write-Observation 'wake_failed' @{ milliseconds = $clock.ElapsedMilliseconds; failure = $_.Exception.GetBaseException().GetType().Name }
    }
    return $true
}

try {
    Write-Observation 'watch_started' @{ model = $initialProfile.Model; pid = $PID; interval_seconds = $IntervalSeconds; until_utc = $watchEnd.ToString('o') }
    while ([datetimeoffset]::UtcNow -lt $watchEnd -and -not (Test-Path -LiteralPath $stopFile)) {
        $probeStart = [datetimeoffset]::UtcNow
        if (-not (Invoke-WatchProbe $probeStart) -or $Once) { break }
        $nextProbe = $probeStart.AddSeconds($IntervalSeconds)
        while ([datetimeoffset]::UtcNow -lt $nextProbe -and [datetimeoffset]::UtcNow -lt $watchEnd -and -not (Test-Path -LiteralPath $stopFile)) {
            $remaining = [math]::Min(($nextProbe - [datetimeoffset]::UtcNow).TotalMilliseconds, ($watchEnd - [datetimeoffset]::UtcNow).TotalMilliseconds)
            if ($remaining -gt 0) { Start-Sleep -Milliseconds ([int][math]::Min($remaining, 5000)) }
        }
    }
} finally {
    $transport.Dispose()
    Write-Observation 'watch_stopped'
}
