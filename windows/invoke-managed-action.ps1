[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Action,
    [string]$ParamsJson = '{}',
    [string]$ParamsBase64 = '',
    [string]$ParamsPath = '',
    [string]$BaseUri = '',
    [string]$ConfigPath = 'C:\ProgramData\Etch\Plugin\server.json',
    [ValidatePattern('^(default|[a-z][a-z0-9-]{0,31})$')][string]$InstanceId = 'default',
    [string]$OutputPath = '',
    # 0 = wait until the job finishes (a healthy job is never cut short).
    [int]$TimeoutSeconds = 0,
    [switch]$IncludeDiagnostics,
    # Accepted for old callers; a client wait timeout is now always a non-zero exit.
    [switch]$FailOnTimeout,
    # Old behaviour: exit 0 when the client stops waiting while the job still runs.
    [switch]$AllowTimeout
)
$ErrorActionPreference = 'Stop'
# >>> etch-nofollow (the same block in every script that writes while elevated; a test keeps the copies identical)
# An elevated write never goes through a link that the runtime user (Modify on C:\Etch and %ProgramData%\Etch\Plugin)
# planted: the target and every ancestor up to the drive root must not be a junction, symbolic link or other reparse
# point (checked before and after), missing folders are created one level at a time and checked, and a file is only
# ever created new (CreateNew, never opened through an existing name) and then moved over the old one.
function Get-EtchPathAttributes([string]$Path){try{[IO.File]::GetAttributes($Path)}catch [IO.FileNotFoundException],[IO.DirectoryNotFoundException]{$null}}
function Assert-EtchNoLink([string]$Path){
    $full=[IO.Path]::GetFullPath($Path);$p=$full
    while($p){
        $attributes=Get-EtchPathAttributes $p
        if($null -ne $attributes -and ($attributes -band [IO.FileAttributes]::ReparsePoint)){throw "Refusing ${full}: $p is a junction, symbolic link or other reparse point; nothing was written there."}
        $p=[IO.Path]::GetDirectoryName($p)
    }
    $full
}
function New-EtchDirectoryNoLink([string]$Path){
    $full=Assert-EtchNoLink $Path;$missing=@();$p=$full
    while($p -and $null -eq (Get-EtchPathAttributes $p)){$missing=@($p)+$missing;$p=[IO.Path]::GetDirectoryName($p)}
    foreach($folder in $missing){$null=[IO.Directory]::CreateDirectory($folder);$null=Assert-EtchNoLink $folder}
    if(-not ((Get-EtchPathAttributes $full) -band [IO.FileAttributes]::Directory)){throw "Refusing ${full}: it is not a folder."}
    $full
}
function New-EtchFileNoFollow([string]$Path,[byte[]]$Bytes){
    $full=Assert-EtchNoLink $Path
    $stream=[IO.File]::Open($full,[IO.FileMode]::CreateNew,[IO.FileAccess]::Write,[IO.FileShare]::None)
    try{if($Bytes.Length -gt 0){$stream.Write($Bytes,0,$Bytes.Length)}}finally{$stream.Dispose()}
    Assert-EtchNoLink $full
}
# The final move is MoveFileEx (a rename): it replaces a link itself, never its target, and fails on a folder or
# junction. File.Replace (ReplaceFileW) and Move-Item -Force are never used on a runtime-user-writable path: the first
# follows a planted link, the second moves the file into a planted folder or junction.
if(-not ('EtchNoFollow.Native' -as [type])){Add-Type -Namespace EtchNoFollow -Name Native -MemberDefinition '[DllImport("kernel32.dll",CharSet=CharSet.Unicode,SetLastError=true)] public static extern bool MoveFileExW(string existingFileName,string newFileName,int flags);'}
function Move-EtchFileNoFollow([string]$Source,[string]$Destination){
    $full=Assert-EtchNoLink $Destination;$null=Assert-EtchNoLink $Source
    $attributes=Get-EtchPathAttributes $full
    if($null -ne $attributes -and ($attributes -band [IO.FileAttributes]::Directory)){throw "Refusing ${full}: it is a folder; nothing was written there."}
    # MOVEFILE_REPLACE_EXISTING (1) | MOVEFILE_WRITE_THROUGH (8); no MOVEFILE_COPY_ALLOWED, so it stays a same-volume rename.
    if(-not [EtchNoFollow.Native]::MoveFileExW($Source,$full,9)){
        $code=[Runtime.InteropServices.Marshal]::GetLastWin32Error()
        throw [IO.IOException]::new("Could not move $Source over ${full}: "+([ComponentModel.Win32Exception]::new($code)).Message,$code)
    }
    Assert-EtchNoLink $full
}
function Write-EtchFileNoFollow([string]$Path,[byte[]]$Bytes,[switch]$KeepExisting){
    $full=Assert-EtchNoLink $Path
    $folder=New-EtchDirectoryNoLink ([IO.Path]::GetDirectoryName($full))
    if($KeepExisting -and $null -ne (Get-EtchPathAttributes $full)){return $full}
    $temporary=Join-Path $folder ('.etch-'+[Guid]::NewGuid().ToString('N')+'.tmp')
    $null=New-EtchFileNoFollow $temporary $Bytes
    try{$null=Move-EtchFileNoFollow $temporary $full}
    finally{if($null -ne (Get-EtchPathAttributes $temporary)){[IO.File]::Delete($temporary)}}
    Assert-EtchNoLink $full
}
function Write-EtchTextNoFollow([string]$Path,[string]$Text){Write-EtchFileNoFollow $Path ([Text.UTF8Encoding]::new($false).GetBytes($Text))}
function Copy-EtchFileNoFollow([string]$Source,[string]$Destination){Write-EtchFileNoFollow $Destination ([IO.File]::ReadAllBytes($Source))}
# <<< etch-nofollow
$OutputEncoding = [Text.UTF8Encoding]::new($false)
[Console]::OutputEncoding = [Text.UTF8Encoding]::new($false)
function Convert-Hex([byte[]]$Bytes) { ([BitConverter]::ToString($Bytes)-replace '-','').ToLowerInvariant() }
function Write-Utf8NoBom([string]$Path,[string]$Text) {
    # Elevated callers (deploy-managed-worker) pass their evidence path: never written through a link.
    $null=Write-EtchTextNoFollow $Path $Text
}
if ($InstanceId -ne 'default' -and -not $PSBoundParameters.ContainsKey('ConfigPath')) {
    $ConfigPath = "C:\ProgramData\Etch\Plugin\instances\$InstanceId\server.json"
}
$config = Get-Content -Raw -LiteralPath $ConfigPath | ConvertFrom-Json
if (-not $BaseUri) { $BaseUri = ([string]$config.prefixes[0]).TrimEnd('/') }
if ($InstanceId -ne 'default') {
    $health = Invoke-RestMethod -Uri "$BaseUri/v1/health" -Headers @{'X-Etch-Instance'=$InstanceId}
    if ($health.instance_id -ne $InstanceId) { throw 'INSTANCE_MISMATCH: selected endpoint is old or belongs to another instance; no job submitted.' }
}
$idempotencyKey="managed-$([guid]::NewGuid().ToString('N'))"
$headers = @{Authorization="Bearer $($config.bearerToken)";'Idempotency-Key'=$idempotencyKey;'X-Etch-Instance'=$InstanceId}
if ($ParamsBase64 -and $ParamsPath) { throw 'Use only one of ParamsBase64 or ParamsPath.' }
if ($ParamsPath) { $ParamsJson = Get-Content -Raw -LiteralPath $ParamsPath }
elseif ($ParamsBase64) { $ParamsJson = [Text.Encoding]::UTF8.GetString([Convert]::FromBase64String($ParamsBase64)) }
$params = $ParamsJson | ConvertFrom-Json
$canonicalParams = $params | ConvertTo-Json -Depth 100 -Compress
$body = [ordered]@{action=$Action;params=$params} | ConvertTo-Json -Depth 100 -Compress
if($config.requireSignedRequests){
    if(-not $config.hmacSecret){throw 'requireSignedRequests is enabled but hmacSecret is missing.'}
    $timestamp=[DateTimeOffset]::UtcNow.ToUnixTimeSeconds().ToString([Globalization.CultureInfo]::InvariantCulture)
    $nonce=[guid]::NewGuid().ToString('N')
    $canonical="$timestamp`n$nonce`n$Action`n$idempotencyKey`n$canonicalParams"
    $hmac=[Security.Cryptography.HMACSHA256]::new([Text.Encoding]::UTF8.GetBytes([string]$config.hmacSecret))
    try{$signature=Convert-Hex ($hmac.ComputeHash([Text.Encoding]::UTF8.GetBytes($canonical)))}finally{$hmac.Dispose()}
    $headers['X-Etch-Timestamp']=$timestamp;$headers['X-Etch-Nonce']=$nonce;$headers['X-Etch-Signature']=$signature
}
$job = Invoke-RestMethod -Method Post -Uri "$BaseUri/v1/jobs" -Headers $headers -ContentType application/json -Body $body
$terminal = @('succeeded','failed','canceled','interrupted')
$deadline = if ($TimeoutSeconds -gt 0) { (Get-Date).AddSeconds($TimeoutSeconds) } else { [DateTime]::MaxValue }
$delayMs = 25
do {
    $job = Invoke-RestMethod -Uri "$BaseUri/v1/jobs/$($job.id)?compact=true" -Headers @{Authorization=$headers.Authorization;'X-Etch-Instance'=$InstanceId}
    if ($job.status -in $terminal) { break }
    Start-Sleep -Milliseconds $delayMs
    $delayMs = [Math]::Min(250, [int]($delayMs * 1.5))
} while ((Get-Date) -lt $deadline)
if ($job.status -notin $terminal) {
    $activity=$null;try{$activity=Invoke-RestMethod -Uri "$BaseUri/v1/activity" -Headers @{Authorization=$headers.Authorization;'X-Etch-Instance'=$InstanceId}}catch{}
    $job|Add-Member -NotePropertyName timedOut -NotePropertyValue $true -Force
    $job|Add-Member -NotePropertyName resumeUri -NotePropertyValue "$BaseUri/v1/jobs/$($job.id)" -Force
    $job|Add-Member -NotePropertyName activity -NotePropertyValue $activity -Force
    $json=$job|ConvertTo-Json -Depth 100
    if($OutputPath){Write-Utf8NoBom $OutputPath $json}
    $json
    if($AllowTimeout){exit 0}
    [Console]::Error.WriteLine("Managed action is still running after the client wait timeout: $Action (job $($job.id)); resume: $BaseUri/v1/jobs/$($job.id)")
    exit 3
}
if ($IncludeDiagnostics) {
    # Poll compactly for throughput, then retrieve the complete terminal
    # envelope only when the caller needs native Messages/lifecycle evidence.
    $job = Invoke-RestMethod -Uri "$BaseUri/v1/jobs/$($job.id)" -Headers @{Authorization=$headers.Authorization;'X-Etch-Instance'=$InstanceId}
}
$json = $job | ConvertTo-Json -Depth 100
if ($OutputPath) {
    Write-Utf8NoBom $OutputPath $json
}
$json
if ($job.status -ne 'succeeded') { exit 1 }
exit 0
