[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Executable,
    [string]$BaseUri='http://127.0.0.1:8766',
    [string]$ConfigPath='C:\ProgramData\Etch\Plugin\server.json',
    [string]$StateRoot='C:\Etch\evidence\managed-watchdog',
    [ValidatePattern('^(default|[a-z][a-z0-9-]{0,31})$')][string]$InstanceId='default',
    [int]$MaximumRestarts=3,
    [int]$RestartWindowMinutes=10,
    [int]$ReadyWaitSeconds=120,
    [int]$GracefulExitSeconds=30
)
$ErrorActionPreference='Stop'
if($InstanceId-ne'default'){
    if(-not$PSBoundParameters.ContainsKey('ConfigPath')){$ConfigPath="C:\ProgramData\Etch\Plugin\instances\$InstanceId\server.json"}
    if(-not$PSBoundParameters.ContainsKey('StateRoot')){$StateRoot=Join-Path (Split-Path -Parent $ConfigPath) 'watchdog'}
}
$env:ETCH_ALTIUM_INSTANCE=$InstanceId
trap {
    try{New-Item -ItemType Directory -Force -Path $StateRoot|Out-Null;[ordered]@{instance_id=$InstanceId;utc=[DateTimeOffset]::UtcNow.ToString('o');message=$_.Exception.Message;position=$_.InvocationInfo.PositionMessage;stack=$_.ScriptStackTrace}|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $StateRoot 'launch-error.json') -Encoding UTF8}catch{}
    exit 1
}
if(-not(Test-Path -LiteralPath $Executable)){throw "Altium executable not found: $Executable"}
$serverConfig=Get-Content -LiteralPath $ConfigPath -Raw|ConvertFrom-Json
if($InstanceId-ne'default'-and-not$PSBoundParameters.ContainsKey('BaseUri')){$BaseUri=([string]$serverConfig.prefixes[0]).TrimEnd('/')}
if($null-ne$serverConfig.watchdogMaximumRestarts){$MaximumRestarts=[int]$serverConfig.watchdogMaximumRestarts}
if($null-ne$serverConfig.watchdogRestartWindowMinutes){$RestartWindowMinutes=[int]$serverConfig.watchdogRestartWindowMinutes}
if($MaximumRestarts-lt 0-or$MaximumRestarts-gt 32-or$RestartWindowMinutes-lt 1-or$RestartWindowMinutes-gt 1440){throw 'Configured watchdog restart policy is outside the bounded range.'}
New-Item -ItemType Directory -Force -Path $StateRoot|Out-Null
$statePath=Join-Path $StateRoot 'state.json'
$plannedStopPath=Join-Path $StateRoot 'planned-stop.requested'
$recyclePath=Join-Path $StateRoot 'recycle-after-job.requested'
if(Test-Path -LiteralPath $plannedStopPath){Remove-Item -LiteralPath $plannedStopPath -Force}
if(Test-Path -LiteralPath $recyclePath){Remove-Item -LiteralPath $recyclePath -Force}

function Read-State {
    if(-not(Test-Path -LiteralPath $statePath)){return [ordered]@{schema='org.etch.altium-watchdog';version='1.0.0';events=@()}}
    try{return Get-Content -LiteralPath $statePath -Raw|ConvertFrom-Json}catch{return [ordered]@{schema='org.etch.altium-watchdog';version='1.0.0';events=@()}}
}
function Write-Event([string]$Kind,[hashtable]$Values){
    $state=Read-State;$events=@($state.events)+@([ordered]@{utc=[DateTimeOffset]::UtcNow.ToString('o');kind=$Kind;details=$Values})
    $result=[ordered]@{schema='org.etch.altium-watchdog';version='1.1.0';instance_id=$InstanceId;process_id=$PID;restart_policy=[ordered]@{source=$ConfigPath;maximum_restarts=$MaximumRestarts;window_minutes=$RestartWindowMinutes};events=@($events|Select-Object -Last 64)}
    $temporary="$statePath.$([guid]::NewGuid().ToString('N')).tmp"
    try{[IO.File]::WriteAllText($temporary,($result|ConvertTo-Json -Depth 12),[Text.UTF8Encoding]::new($false));Move-Item -LiteralPath $temporary -Destination $statePath -Force}finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force}}
}
function Recent-RestartCount {
    $cutoff=[DateTimeOffset]::UtcNow.AddMinutes(-$RestartWindowMinutes)
    @((Read-State).events|Where-Object{$_.kind-eq'unexpected-exit'-and[DateTimeOffset]::Parse($_.utc)-ge$cutoff}).Count
}
function Recovery-Snapshot {
    try{
        $config=Get-Content -LiteralPath $ConfigPath -Raw|ConvertFrom-Json
        $headers=@{Authorization="Bearer $($config.bearerToken)";'X-Etch-Instance'=$InstanceId}
        Invoke-RestMethod -Uri "$BaseUri/v1/recovery" -Headers $headers -TimeoutSec 5
    }catch{return [ordered]@{unavailable=$true;error=$_.Exception.Message}}
}

while($true){
    $recent=Recent-RestartCount
    if($recent-ge$MaximumRestarts){Write-Event 'restart-budget-exhausted' @{recent_restarts=$recent;maximum=$MaximumRestarts;window_minutes=$RestartWindowMinutes};exit 75}
    $started=[DateTimeOffset]::UtcNow
    $process=Start-Process -FilePath $Executable -PassThru
    Write-Event 'launched' @{altium_process_id=$process.Id;restart_ordinal=$recent}
    $readyDeadline=(Get-Date).AddSeconds($ReadyWaitSeconds);$ready=$false
    do{
        if($process.HasExited){break}
        try{$health=Invoke-RestMethod -Uri "$BaseUri/v1/health" -TimeoutSec 2;if($health.process_id-eq$process.Id-and($health.instance_id-eq$InstanceId-or($InstanceId-eq'default'-and-not$health.instance_id))){$ready=$true;break}}catch{}
        Start-Sleep -Milliseconds 500
    }while((Get-Date)-lt$readyDeadline)
    if($ready){$recovery=Recovery-Snapshot;Write-Event 'ready' @{altium_process_id=$process.Id;startup_ms=[Math]::Round(([DateTimeOffset]::UtcNow-$started).TotalMilliseconds,3);recovery=$recovery}}
    elseif(-not$process.HasExited){Write-Event 'startup-still-loading' @{altium_process_id=$process.Id;wait_seconds=$ReadyWaitSeconds}}
    while(-not $process.HasExited){
        if(Test-Path -LiteralPath $recyclePath){
            try{
                $readyProbe=Invoke-RestMethod -Uri "$BaseUri/v1/ready" -TimeoutSec 2
                if($readyProbe.status -eq 'ready'-and$readyProbe.process_id-eq$process.Id-and($readyProbe.instance_id-eq$InstanceId-or($InstanceId-eq'default'-and-not$readyProbe.instance_id))){
                    Write-Event 'planned-recycle-requested' @{altium_process_id=$process.Id}
                    # WM_CLOSE first (this task runs in X2's interactive session): Altium writes its LastWorkspace state on a
                    # normal exit, so a project closed before the recycle stays closed. A force-kill keeps the old state and the
                    # next X2 reopens it. A modal that blocks the exit (failed closed by the dialog monitor) or a hang ends in
                    # the force-kill after the bounded wait; nothing is ever saved by this path.
                    $closeSent=$false;try{$process.Refresh();$closeSent=$process.CloseMainWindow()}catch{}
                    $graceful=$closeSent -and $process.WaitForExit($GracefulExitSeconds*1000)
                    if(-not $graceful){Stop-Process -Id $process.Id -Force -ErrorAction SilentlyContinue}
                    Write-Event 'planned-recycle-stop' @{altium_process_id=$process.Id;close_sent=$closeSent;graceful=$graceful;wait_seconds=$GracefulExitSeconds}
                    break
                }
            }catch{}
        }
        Start-Sleep -Seconds 2
    }
    if(-not $process.HasExited){$process.WaitForExit()}
    $exitCode=$process.ExitCode
    if(Test-Path -LiteralPath $recyclePath){
        Remove-Item -LiteralPath $recyclePath -Force
        Write-Event 'planned-recycle' @{altium_process_id=$process.Id;exit_code_signed=$exitCode;lifetime_ms=[Math]::Round(([DateTimeOffset]::UtcNow-$started).TotalMilliseconds,3)}
        Start-Sleep -Seconds 2
        continue
    }
    if(Test-Path -LiteralPath $plannedStopPath){Remove-Item -LiteralPath $plannedStopPath -Force;Write-Event 'planned-stop' @{altium_process_id=$process.Id;exit_code_signed=$exitCode;lifetime_ms=[Math]::Round(([DateTimeOffset]::UtcNow-$started).TotalMilliseconds,3)};exit 0}
    $unsignedExit=[BitConverter]::ToUInt32([BitConverter]::GetBytes([int]$exitCode),0)
    Write-Event 'unexpected-exit' @{altium_process_id=$process.Id;exit_code_signed=$exitCode;exit_code_hex=('0x{0:X8}'-f$unsignedExit);lifetime_ms=[Math]::Round(([DateTimeOffset]::UtcNow-$started).TotalMilliseconds,3);was_ready=$ready}
    $delay=@(5,15,30)[[Math]::Min((Recent-RestartCount)-1,2)];Start-Sleep -Seconds $delay
}
