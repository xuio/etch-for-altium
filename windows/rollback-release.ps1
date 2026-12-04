[CmdletBinding()]
param(
    [string]$InstallRoot='C:\ProgramData\Etch',
    [string]$InstallReceipt=''
)
$ErrorActionPreference='Stop'
if(Get-Process -Name X2 -ErrorAction SilentlyContinue){throw 'Close Altium before rollback.'}
# Elevated: it runs a script named by the receipt, so the receipt, active.json and that script must be files only
# SYSTEM/Administrators can change, and both release roots must be immutable releases under <InstallRoot>\releases.
function Assert-AdminOnlyFile([string]$Path,[string]$What){
    $item=Get-Item -LiteralPath $Path -Force
    if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "$What is a link: $Path"}
    $acl=Get-Acl -LiteralPath $Path
    $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    if(@('S-1-5-18','S-1-5-32-544') -notcontains $owner){throw "$What is owned by $owner, not Administrators/SYSTEM: $Path (re-run etch setup, then roll back with its new receipt)"}
    $writeRights=[Security.AccessControl.FileSystemRights]'WriteData,AppendData,WriteAttributes,WriteExtendedAttributes,Delete,ChangePermissions,TakeOwnership'
    $writers=@($acl.Access|Where-Object{$_.AccessControlType -eq 'Allow' -and ($_.FileSystemRights -band $writeRights) -ne 0}|ForEach-Object{
        try{$_.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value}catch{$_.IdentityReference.Value}}|Where-Object{@('S-1-5-18','S-1-5-32-544') -notcontains $_})
    if($writers.Count -gt 0){throw "$What can be changed by $($writers -join ', '), not only Administrators/SYSTEM: $Path"}
}
$releasesRoot=[IO.Path]::GetFullPath((Join-Path $InstallRoot 'releases'))+'\'
function Assert-ReleaseRoot([string]$Path,[string]$What){
    $full=[IO.Path]::GetFullPath($Path).TrimEnd('\')
    if(-not $full.StartsWith($releasesRoot,[StringComparison]::OrdinalIgnoreCase) -or $full.Substring($releasesRoot.Length) -notmatch '^[A-Za-z0-9_.-]{1,96}$'){throw "$What is not a release under ${releasesRoot}: $Path"}
    if((Get-Item -LiteralPath $full -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw "$What is a link: $Path"}
    return $full
}
if(-not $InstallReceipt){$activeFile=Join-Path $InstallRoot 'active.json';Assert-AdminOnlyFile $activeFile 'active.json';$active=Get-Content -Raw -LiteralPath $activeFile|ConvertFrom-Json;$InstallReceipt=Join-Path $InstallRoot "receipts\install-$($active.release_id).json"}
Assert-AdminOnlyFile $InstallReceipt 'Install receipt'
$receipt=Get-Content -Raw -LiteralPath $InstallReceipt|ConvertFrom-Json
if(-not$receipt.previous_release_root-or-not(Test-Path -LiteralPath $receipt.previous_release_root)){throw 'Install receipt has no available previous release.'}
$previousRoot=Assert-ReleaseRoot $receipt.previous_release_root 'Previous release'
if($receipt.plugin_receipt){
    $rollbackScript=Join-Path (Assert-ReleaseRoot $receipt.release_root 'Release') 'windows\rollback-managed-plugin.ps1'
    Assert-AdminOnlyFile $rollbackScript 'Rollback script'
    & $rollbackScript -ReceiptPath $receipt.plugin_receipt -OutputReceipt (Join-Path $InstallRoot "receipts\plugin-rollback-$($receipt.release_id).json")
}
$previousPlugin=Get-ChildItem -LiteralPath (Join-Path $InstallRoot 'receipts') -Filter "plugin-$($receipt.previous_release_id).json" -File|Select-Object -First 1
$previousPluginPath=if($previousPlugin){$previousPlugin.FullName}else{$null}
$active=[ordered]@{schema='org.etch.altium-automation.active-release';version='1.0.0';release_id=$receipt.previous_release_id;release_root=$previousRoot;plugin_receipt=$previousPluginPath;activated_utc=[DateTime]::UtcNow.ToString('o');rolled_back_from=$receipt.release_id}
$active|ConvertTo-Json -Depth 6|Set-Content -LiteralPath (Join-Path $InstallRoot 'active.json') -Encoding UTF8
[ordered]@{schema='org.etch.altium-automation.rollback-receipt';version='1.0.0';status='rolled-back';from_release=$receipt.release_id;to_release=$receipt.previous_release_id;completed_utc=[DateTime]::UtcNow.ToString('o')}|ConvertTo-Json -Depth 6
