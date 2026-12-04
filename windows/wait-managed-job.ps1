[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Id,
    [string]$BaseUri='http://127.0.0.1:8766',
    [string]$ConfigPath='C:\ProgramData\Etch\Plugin\server.json',
    [int]$TimeoutSeconds=600,
    [int]$PollMilliseconds=100,
    [switch]$FailOnTimeout
)
$ErrorActionPreference='Stop'
if($TimeoutSeconds-lt 1){throw 'TimeoutSeconds must be positive.'}
if($PollMilliseconds-lt 25-or$PollMilliseconds-gt 5000){throw 'PollMilliseconds must be between 25 and 5000.'}
$config=Get-Content -LiteralPath $ConfigPath -Raw|ConvertFrom-Json
$headers=@{Authorization="Bearer $($config.bearerToken)"}
$deadline=(Get-Date).AddSeconds($TimeoutSeconds)
do{
    $job=Invoke-RestMethod -Uri "$BaseUri/v1/jobs/$Id" -Headers $headers
    if($job.status-in@('succeeded','failed','canceled')){$job|ConvertTo-Json -Depth 100;exit $(if($job.status-eq'succeeded'){0}else{1})}
    Start-Sleep -Milliseconds $PollMilliseconds
}while((Get-Date)-lt$deadline)
$activity=$null;try{$activity=Invoke-RestMethod -Uri "$BaseUri/v1/activity" -Headers $headers}catch{}
$job|Add-Member -NotePropertyName timedOut -NotePropertyValue $true -Force
$job|Add-Member -NotePropertyName resumeUri -NotePropertyValue "$BaseUri/v1/jobs/$Id" -Force
$job|Add-Member -NotePropertyName activity -NotePropertyValue $activity -Force
$job|ConvertTo-Json -Depth 100
if($FailOnTimeout){throw "Managed job is still running after the client wait timeout: $Id"}
