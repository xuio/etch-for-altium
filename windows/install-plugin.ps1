[CmdletBinding()]
param(
    [string]$SourceRoot = (Split-Path -Parent $PSScriptRoot),
    [string]$BuildOutput = '',
    [string]$AltiumExtensionRoot = '',
    # Receipts, registry backups and release history steer elevated rollback steps: they live under %ProgramData%\Etch,
    # writable by SYSTEM and Administrators only (Protect-EtchTree below).
    [string]$ReceiptPath = 'C:\ProgramData\Etch\receipts\managed-plugin-install.json',
    [string]$ReleaseId = '',
    [string]$ExpectedDllSha256 = '',
    [string]$HistoryRoot = 'C:\ProgramData\Etch\managed-plugin-releases',
    # The Windows account that runs Altium. etch setup always passes it; without it exactly one desktop user must exist.
    [string]$RuntimeUser = '',
    # The default allowed root, work root and evidence folder: SYSTEM + Administrators + the runtime user only.
    [string]$DataRoot = 'C:\Etch',
    # Only (re)apply the ACLs (plugin config, %ProgramData%\Etch, the data root; no install); with -DryRun print the plan and current state.
    [switch]$ProtectConfigOnly,
    # Only protect %ProgramData%\Etch and the data root (no config, no install). install-release.ps1 and the offline
    # installer run this first, so nothing is written below either root while a non-admin can still write there.
    [switch]$ProtectRootsOnly,
    [switch]$DryRun,
    # Per-instance host build (host pin): install this build for ONE instance only. The build goes to the admin-only
    # %ProgramData%\Etch\host-builds\<ReleaseId>\, the pin to host-pins\<InstanceId>.json (the old pin is kept as
    # <InstanceId>.previous.json) and the instance's worker\current is written from the same build. The Altium
    # extension registry and every other instance stay as they are, so Altium may keep running; the caller restarts
    # only this instance. The registered build loads the pinned one at that instance's next Altium start.
    [ValidatePattern('^(default|[a-z][a-z0-9-]{0,31})$')][string]$InstanceId = '',
    # With -InstanceId: swap back to the previous pin (or, without one, remove the pin = back to the shared build).
    [switch]$Previous,
    # With -InstanceId: remove the pin (back to the shared build) even when a previous pin exists.
    [switch]$Unpin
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
if($DryRun -and -not ($ProtectConfigOnly -or $ProtectRootsOnly)){throw '-DryRun only goes with -ProtectConfigOnly or -ProtectRootsOnly; the install itself has no dry run.'}
# %ProgramData%\Etch\Plugin holds server.json (bearer token + HMAC secret) for the default instance and each
# instances\<id>. ProgramData grants BUILTIN\Users read by inheritance, so the tree is cut off from it: inheritance
# broken, explicit ACEs only for SYSTEM, Administrators and the Altium runtime user (any other explicit ACE on the
# root, e.g. an earlier runtime user, is removed), children (instance folders, every server.json) reset to inherit
# exactly that. Verified against that allowlist afterwards. Idempotent; -DryRun prints the plan and current state.
function Get-EtchSid([string]$Identity){
    try{([Security.Principal.NTAccount]$Identity).Translate([Security.Principal.SecurityIdentifier]).Value}
    catch{throw "Cannot resolve the Windows account '$Identity' to a SID."}
}
function Get-AceSid($Rule){
    try{$Rule.IdentityReference.Translate([Security.Principal.SecurityIdentifier]).Value}catch{$Rule.IdentityReference.Value}
}
# Lists a tree WITHOUT following links. Any junction, symbolic link or other reparse point at or below $Root is
# refused, so no recursive icacls can be steered onto a folder outside the tree (icacls /T follows child links).
# Every recursive icacls also gets /L (act on a link itself, never its target), in case a link appears after this walk.
# Other instances keep writing runtime files (instances\<id>\document-locks\*.json) while this runs: an entry that
# vanishes between its listing and its read is skipped (a file that no longer exists cannot carry trust). Only "not
# found" is skipped (also when the same name is created again right after); every other error (access denied, sharing
# violation) stays fatal. PS 5.1 reports a folder that vanished between its listing and its read as ItemNotFound, as a
# plain IOException with the generic COR_E_IO code ("Could not find item ...") or as Win32 error 2/3.
function Test-EtchVanished($ErrorRecord){
    $e=$ErrorRecord.Exception
    while($e){
        if($e -is [Management.Automation.ItemNotFoundException] -or $e -is [IO.FileNotFoundException] -or $e -is [IO.DirectoryNotFoundException]){return $true}
        if(($e.GetType() -eq [IO.IOException] -and $e.HResult -eq -2146232800) -or ($e -is [ComponentModel.Win32Exception] -and @(2,3) -contains $e.NativeErrorCode)){return $true}
        $e=$e.InnerException
    }
    $false
}
# A per-instance install never reads another instance's worker shadow folder (BATCH-FIX24 F35): that instance's
# worker reload creates and deletes shadow copies while this runs (F25A-LIVE: Get-Acl on a vanished
# instances\par4\worker\shadow\<gen> folder failed a par8 install). A shared install runs with every secondary closed.
function Test-EtchForeignShadow([string]$Path){
    if(-not $InstanceId){return $false}
    $m=[regex]::Match($Path,'\\instances\\([^\\]+)\\worker\\shadow$','IgnoreCase')
    $m.Success -and $m.Groups[1].Value -ne $InstanceId
}
function Get-EtchTreeEntries([string]$Root){
    $top=Get-Item -LiteralPath $Root -Force
    if($top.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Refusing ${Root}: it is a junction or symbolic link."}
    $entries=New-Object System.Collections.Generic.List[object]
    $pending=New-Object System.Collections.Generic.Stack[string]
    $pending.Push($top.FullName)
    while($pending.Count -gt 0){
        $folder=$pending.Pop()
        try{$items=@(Get-ChildItem -LiteralPath $folder -Force -ErrorAction Stop)}catch{if(Test-EtchVanished $_){continue};throw}
        foreach($item in $items){
            if($item.PSIsContainer -and (Test-EtchForeignShadow $item.FullName)){continue}
            if($item.Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Refusing ${Root}: $($item.FullName) is a junction, symbolic link or other reparse point. Remove it, then re-run."}
            $entries.Add($item)
            if($item.PSIsContainer){$pending.Push($item.FullName)}
        }
    }
    ,$entries
}
function Get-EtchConfigAclState([string]$Root,[string[]]$Allowed){
    $paths=@($Root)
    $instances=Join-Path $Root 'instances'
    if(Test-Path -LiteralPath $instances){$paths+=@($instances)+@(Get-ChildItem -LiteralPath $instances -Directory -Force|ForEach-Object FullName)}
    $paths+=@((Get-EtchTreeEntries $Root)|Where-Object{-not $_.PSIsContainer -and $_.Name -eq 'server.json'}|ForEach-Object FullName)
    @($paths|Select-Object -Unique|ForEach-Object{
        $path=$_
        try{$acl=Get-Acl -LiteralPath $path -ErrorAction Stop}catch{if(Test-EtchVanished $_){return};throw}
        $other=@($acl.Access|Where-Object{$Allowed -notcontains (Get-AceSid $_)}|ForEach-Object{"$($_.IdentityReference):$($_.AccessControlType):$($_.FileSystemRights)$(if($_.IsInherited){' (inherited)'})"})
        $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        $isRoot=$path -eq $Root
        $inheritanceOk=if($isRoot){$acl.AreAccessRulesProtected}else{-not $acl.AreAccessRulesProtected}
        [ordered]@{path=$path;owner=$owner;owner_ok=(@('S-1-5-32-544','S-1-5-18') -contains $owner);inheritance=$(if($isRoot){'protected'}else{'inherits'});inheritance_ok=$inheritanceOk;other_access=$other}
    })
}
# Owners of the config tree: SYSTEM, Administrators or the runtime user (it works in this tree), the root and every
# entry below it. Anyone else means another account created or filled the folder (e.g. a planted server.json or
# worker\current\Etch.Worker.dll): refused, never re-owned into trust. Links are refused by Get-EtchTreeEntries.
function Assert-EtchConfigOwners([string]$Root,[string[]]$Allowed){
    $bad=@(foreach($path in @($Root)+@((Get-EtchTreeEntries $Root)|ForEach-Object FullName)){
        try{$acl=Get-Acl -LiteralPath $path -ErrorAction Stop}catch{if(Test-EtchVanished $_){continue};throw}
        $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if($Allowed -notcontains $owner){"$path (owner $owner)"}
    })
    if($bad.Count -gt 0){throw "Refusing ${Root}: entries are not owned by SYSTEM, Administrators or the runtime user, so someone else may have planted them: $(($bad|Select-Object -First 10) -join '; '). Inspect the folder, move it away, then re-run."}
}
function Protect-EtchConfigAcl([string]$Root,[string]$RuntimeUser,[switch]$DryRun){
    if(-not$RuntimeUser){throw 'Protect-EtchConfigAcl needs the Altium runtime user.'}
    $allowed=@('S-1-5-18','S-1-5-32-544',(Get-EtchSid $RuntimeUser))
    # Before any change: no link anywhere below, and no entry owned by anyone outside the allowlist.
    Assert-EtchConfigOwners $Root $allowed
    $stale=@((Get-Acl -LiteralPath $Root).Access|Where-Object{-not $_.IsInherited}|ForEach-Object{Get-AceSid $_}|Where-Object{$allowed -notcontains $_}|Select-Object -Unique)
    # No /C: icacls stops (non-zero exit) at the first file it cannot process instead of skipping it. The root alone
    # first (owner Administrators, no /T), then its ACL: nobody else can add entries once it is locked. Only then, after
    # the tree is checked again, are the children re-owned and reset (/T /L, never through a link).
    $commands=@(,@($Root,'/setowner','*S-1-5-32-544','/Q'))
    $commands+=,@($Root,'/inheritance:r','/grant:r','*S-1-5-18:(OI)(CI)(F)','*S-1-5-32-544:(OI)(CI)(F)',"*$($allowed[2]):(OI)(CI)(M)",'/Q')
    if($stale.Count -gt 0){$commands+=,(@($Root,'/remove')+@($stale|ForEach-Object{"*$_"})+@('/Q'))}
    $rootCommandCount=$commands.Count
    $commands+=,@((Join-Path $Root '*'),'/setowner','*S-1-5-32-544','/T','/L','/Q')
    $commands+=,@((Join-Path $Root '*'),'/reset','/T','/L','/Q')
    $plan=[ordered]@{root=$Root;runtime_user=$RuntimeUser;allowed_sids=$allowed;dry_run=[bool]$DryRun;commands=@($commands|ForEach-Object{'icacls '+($_ -join ' ')})}
    if($DryRun){$plan.current=@(Get-EtchConfigAclState $Root $allowed);return $plan}
    $run={param($arguments)
        $output=@(& icacls.exe @arguments 2>&1|ForEach-Object{"$_"})
        if($LASTEXITCODE-ne0 -or ($output -match 'Failed processing [1-9]')){throw "icacls failed ($LASTEXITCODE): icacls $($arguments -join ' '): $($output -join ' ')"}
    }
    foreach($arguments in @($commands|Select-Object -First $rootCommandCount)){& $run $arguments}
    # The root is locked now: check the tree again (links and owners), then the recursive part.
    Assert-EtchConfigOwners $Root $allowed
    if(@(Get-ChildItem -LiteralPath $Root -Force -ErrorAction Stop).Count -gt 0){
        foreach($arguments in @($commands|Select-Object -Skip $rootCommandCount)){$null=Get-EtchTreeEntries $Root;& $run $arguments}
    }
    $state=@(Get-EtchConfigAclState $Root $allowed)
    $bad=@($state|Where-Object{$_.other_access.Count -gt 0 -or -not $_.inheritance_ok -or -not $_.owner_ok})
    if($bad.Count -gt 0){throw "Plugin config ACL is not SYSTEM + Administrators + ${RuntimeUser} only (owner Administrators): $(($bad|ForEach-Object{"$($_.path) owner=$($_.owner) [$($_.other_access -join ', ')]"}) -join '; ')"}
    $plan.verified=$state
    return $plan
}
# %ProgramData%\Etch (receipts, registry backups, release history) and the data root (C:\Etch: allowed root, work root,
# evidence, backups) get the shape of the config tree: owner Administrators, inheritance broken, SYSTEM + Administrators
# full control and the runtime user Modify (data root) or Read (admin root); nobody else (no Users/Authenticated Users).
# A root that already exists and is owned by anyone else is refused: another user may have planted it. The admin root
# must be owned by Administrators or SYSTEM, root and files (Assert-EtchTreeOwners). No link is followed anywhere
# (Get-EtchTreeEntries, icacls /L). Children are reset to inherit (owner Administrators), except -Keep (the separately
# protected Plugin config tree). The recursive part runs only while the root is not yet right, so re-runs are cheap;
# a data root (M) that is already right is not enumerated at all (plan.tree_scan false).
# Idempotent; -DryRun prints the plan.
function Get-EtchTreeState([string]$Root,[string[]]$Allowed,[string]$UserSid,[string]$UserRights){
    $acl=Get-Acl -LiteralPath $Root
    $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
    $other=@($acl.Access|Where-Object{$Allowed -notcontains (Get-AceSid $_)}|ForEach-Object{"$($_.IdentityReference):$($_.AccessControlType):$($_.FileSystemRights)"})
    $modify=[Security.AccessControl.FileSystemRights]::Modify;$write=[Security.AccessControl.FileSystemRights]::Write
    $user=@($acl.Access|Where-Object{(Get-AceSid $_) -eq $UserSid -and $_.AccessControlType -eq 'Allow' -and -not $_.IsInherited})
    $userOk=$user.Count -gt 0 -and $(if($UserRights -eq 'M'){@($user|Where-Object{($_.FileSystemRights -band $modify) -eq $modify}).Count -gt 0}else{@($user|Where-Object{($_.FileSystemRights -band $write) -ne 0}).Count -eq 0})
    [ordered]@{path=$Root;owner=$owner;owner_ok=($owner -eq 'S-1-5-32-544');protected=$acl.AreAccessRulesProtected;user_ok=$userOk;other_access=$other}
}
function New-EtchProtectedDirectory([string]$Path,[string]$UserSid,[string]$UserRights){
    $security=New-Object Security.AccessControl.DirectorySecurity
    $security.SetAccessRuleProtection($true,$false)
    $security.SetOwner((New-Object Security.Principal.SecurityIdentifier 'S-1-5-32-544'))
    foreach($rule in @(@('S-1-5-18','FullControl'),@('S-1-5-32-544','FullControl'),@($UserSid,$(if($UserRights -eq 'M'){'Modify'}else{'ReadAndExecute'})))){
        $security.AddAccessRule((New-Object Security.AccessControl.FileSystemAccessRule((New-Object Security.Principal.SecurityIdentifier $rule[0]),$rule[1],'ContainerInherit,ObjectInherit','None','Allow')))
    }
    $info=New-Object IO.DirectoryInfo $Path
    if($PSVersionTable.PSEdition -eq 'Core'){[IO.FileSystemAclExtensions]::Create($info,$security)}else{$info.Create($security)}
}
# Owners of an existing tree. RX (the admin root: receipts, release history and rollback scripts that run elevated)
# must be owned by SYSTEM or Administrators, the root and every descendant, except inside the -Keep / -Writable
# subtrees, which the runtime user may own. A non-admin owner means someone else created or filled the folder before
# setup ran: it is refused and never re-owned into trust (re-owning would let planted files pass the admin-only checks
# of the rollback scripts). M (the data root) is the runtime user's working area, so it may own files there.
function Assert-EtchTreeOwners([string]$Root,$Entries,[string]$UserSid,[string]$UserRights,[string[]]$Keep=@(),[string[]]$Writable=@()){
    if($UserRights -ne 'RX'){return}
    $admins=@('S-1-5-18','S-1-5-32-544')
    $rootFull=(Get-Item -LiteralPath $Root -Force).FullName.TrimEnd('\')
    $bad=@(foreach($item in $Entries){
        $top=$item.FullName.Substring($rootFull.Length).TrimStart('\').Split('\')[0]
        $owners=if($Keep -contains $top -or $Writable -contains $top){$admins+@($UserSid)}else{$admins}
        try{$acl=Get-Acl -LiteralPath $item.FullName -ErrorAction Stop}catch{if(Test-EtchVanished $_){continue};throw}
        $owner=$acl.GetOwner([Security.Principal.SecurityIdentifier]).Value
        if($owners -notcontains $owner){"$($item.FullName) (owner $owner)"}
    })
    if($bad.Count -gt 0){throw "Refusing ${Root}: files below it are not owned by Administrators or SYSTEM, so someone else may have planted them: $(($bad|Select-Object -First 10) -join '; '). Inspect the folder, move it away, then re-run."}
}
function Protect-EtchTree([string]$Root,[string]$RuntimeUser,[ValidateSet('M','RX')][string]$UserRights,[string[]]$Keep=@(),[string[]]$Writable=@(),[switch]$DryRun){
    if(-not$RuntimeUser){throw 'Protect-EtchTree needs the Altium runtime user.'}
    $userSid=Get-EtchSid $RuntimeUser
    $allowed=@('S-1-5-18','S-1-5-32-544',$userSid)
    # The admin root (RX) is never accepted from the runtime user: only an elevated setup creates it.
    $rootOwners=if($UserRights -eq 'RX'){@('S-1-5-18','S-1-5-32-544')}else{$allowed}
    $plan=[ordered]@{root=$Root;runtime_user=$RuntimeUser;user_rights=$UserRights;dry_run=[bool]$DryRun;exists=(Test-Path -LiteralPath $Root);commands=@()}
    $state=$null
    if($plan.exists){
        $state=Get-EtchTreeState $Root $allowed $userSid $UserRights
        if($rootOwners -notcontains $state.owner){throw "Refusing ${Root}: it already exists and is owned by $($state.owner), not $(if($UserRights -eq 'RX'){'Administrators or SYSTEM'}else{"Administrators, SYSTEM or $RuntimeUser"}) (another user may have created it). Inspect it, move it away, then re-run."}
        $plan.current=$state
    }
    $done=$null -ne $state -and $state.owner_ok -and $state.protected -and $state.user_ok -and $state.other_access.Count -eq 0
    # Before any change: no links anywhere below, and (RX) no file owned by anyone but SYSTEM or Administrators.
    # RX (admin root, elevated rollback scripts, -Writable reset recursively below) is walked on EVERY run, so a junction
    # planted under an already-protected admin root is refused too. M (the data root, C:\Etch) is walked only while its
    # root is not yet right, i.e. only when recursive icacls follow: an already-right data root is never enumerated
    # (nothing below it is touched afterwards; its runtime-data subtrees such as instances\ hold ~10^6 entries, and a
    # walk of them made every install take 35 min). The runtime user may add links there at any time anyway.
    $plan.tree_scan=[bool]($plan.exists -and ($UserRights -eq 'RX' -or -not $done))
    if($plan.tree_scan){Assert-EtchTreeOwners $Root (Get-EtchTreeEntries $Root) $userSid $UserRights $Keep $Writable}
    $commands=@()
    if(-not $done){
        $stale=@(if($plan.exists){(Get-Acl -LiteralPath $Root).Access|Where-Object{-not $_.IsInherited}|ForEach-Object{Get-AceSid $_}|Where-Object{$allowed -notcontains $_}|Select-Object -Unique})
        # The root alone first (no /T): nothing below it is re-owned before the root is locked and the tree checked again.
        $commands+=,@($Root,'/setowner','*S-1-5-32-544','/Q')
        $commands+=,@($Root,'/inheritance:r','/grant:r','*S-1-5-18:(OI)(CI)(F)','*S-1-5-32-544:(OI)(CI)(F)',"*${userSid}:(OI)(CI)($UserRights)",'/Q')
        if($stale.Count -gt 0){$commands+=,(@($Root,'/remove')+@($stale|ForEach-Object{"*$_"})+@('/Q'))}
        # Children are listed again AFTER the root is locked (below), so none can be added in between.
        if($plan.exists){foreach($child in @(Get-ChildItem -LiteralPath $Root -Force -ErrorAction Stop|Where-Object{$Keep -notcontains $_.Name -and $Writable -notcontains $_.Name})){$commands+=,@($child.FullName,'/setowner','*S-1-5-32-544','/T','/L','/Q');$commands+=,@($child.FullName,'/reset','/T','/L','/Q')}}
    }
    $rootCommandCount=[Math]::Min($commands.Count,$(if($done){0}elseif($stale.Count -gt 0){3}else{2}))
    # -Writable children (the plugin's own cache, e.g. provider-assets): the root's ACL plus the runtime user Modify.
    foreach($name in $Writable){$child=Join-Path $Root $name;$commands+=,@($child,'/reset','/T','/L','/Q');$commands+=,@($child,'/grant:r',"*${userSid}:(OI)(CI)(M)",'/Q')}
    $plan.commands=@($commands|ForEach-Object{'icacls '+($_ -join ' ')})
    if($DryRun){return $plan}
    # A new root is created WITH its final ACL (no moment in which it inherits ProgramData's / C:\'s "Users: create").
    if(-not $plan.exists){New-EtchProtectedDirectory $Root $userSid $UserRights}
    if((Get-Item -LiteralPath $Root -Force).Attributes -band [IO.FileAttributes]::ReparsePoint){throw "Refusing ${Root}: it is a junction or symbolic link."}
    $run={param($arguments)
        $output=@(& icacls.exe @arguments 2>&1|ForEach-Object{"$_"})
        if($LASTEXITCODE-ne0 -or ($output -match 'Failed processing [1-9]')){throw "icacls failed ($LASTEXITCODE): icacls $($arguments -join ' '): $($output -join ' ')"}
    }
    foreach($arguments in @($commands|Select-Object -First $rootCommandCount)){& $run $arguments}
    if(-not $done -and $plan.exists){
        # The root is locked now: check the tree again (RX owners; for M the per-child walks below refuse links), then
        # re-own and reset each child (never through a link).
        if($UserRights -eq 'RX'){Assert-EtchTreeOwners $Root (Get-EtchTreeEntries $Root) $userSid $UserRights $Keep $Writable}
        # Each child subtree is walked again right before EACH icacls (a link planted after the walk above is refused).
        foreach($child in @(Get-ChildItem -LiteralPath $Root -Force -ErrorAction Stop|Where-Object{$Keep -notcontains $_.Name -and $Writable -notcontains $_.Name})){
            $null=Get-EtchTreeEntries $child.FullName;& $run @($child.FullName,'/setowner','*S-1-5-32-544','/T','/L','/Q')
            $null=Get-EtchTreeEntries $child.FullName;& $run @($child.FullName,'/reset','/T','/L','/Q')
        }
    }
    foreach($name in $Writable){New-Item -ItemType Directory -Path (Join-Path $Root $name) -Force|Out-Null}
    foreach($name in $Writable){$child=Join-Path $Root $name;$null=Get-EtchTreeEntries $child;& $run @($child,'/reset','/T','/L','/Q');& $run @($child,'/grant:r',"*${userSid}:(OI)(CI)(M)",'/Q')}
    $state=Get-EtchTreeState $Root $allowed $userSid $UserRights
    if(-not($state.owner_ok -and $state.protected -and $state.user_ok -and $state.other_access.Count -eq 0)){throw "$Root is not SYSTEM + Administrators + ${RuntimeUser} ($UserRights) only (owner Administrators): owner=$($state.owner) [$($state.other_access -join ', ')]"}
    $plan.verified=$state
    return $plan
}
function Resolve-EtchRuntimeUser([string]$RuntimeUser){
    if($RuntimeUser){return $RuntimeUser}
    # Never a guess among several users (the lowest session's desktop owner can be anyone): exactly one, else refuse.
    $users=@(Get-Process explorer -IncludeUserName -ErrorAction SilentlyContinue|Where-Object UserName|ForEach-Object UserName|Sort-Object -Unique)
    if($users.Count -ne 1){throw "Pass -RuntimeUser <DOMAIN\user>, the account that runs Altium ($(if($users.Count){'several desktop users: '+($users -join ', ')}else{'no desktop user found'}))."}
    return $users[0]
}
$programDataEtch=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch'
if($ProtectConfigOnly){
    $runtimeRoot=Join-Path $programDataEtch 'Plugin'
    if(-not(Test-Path -LiteralPath $runtimeRoot)){throw "Plugin config folder not found: $runtimeRoot"}
    $RuntimeUser=Resolve-EtchRuntimeUser $RuntimeUser
    # The admin root first: its tree check (links, and nobody but SYSTEM/Administrators/the runtime user owning
    # anything in Plugin) runs before the config tree is touched.
    [ordered]@{
        admin_root=(Protect-EtchTree -Root $programDataEtch -RuntimeUser $RuntimeUser -UserRights RX -Keep @('Plugin') -Writable @('provider-assets') -DryRun:$DryRun)
        config=(Protect-EtchConfigAcl -Root $runtimeRoot -RuntimeUser $RuntimeUser -DryRun:$DryRun)
        data_root=(Protect-EtchTree -Root $DataRoot -RuntimeUser $RuntimeUser -UserRights M -DryRun:$DryRun)
    }|ConvertTo-Json -Depth 6
    return
}
if($ProtectRootsOnly){
    $RuntimeUser=Resolve-EtchRuntimeUser $RuntimeUser
    [ordered]@{
        admin_root=(Protect-EtchTree -Root $programDataEtch -RuntimeUser $RuntimeUser -UserRights RX -Keep @('Plugin') -Writable @('provider-assets') -DryRun:$DryRun)
        data_root=(Protect-EtchTree -Root $DataRoot -RuntimeUser $RuntimeUser -UserRights M -DryRun:$DryRun)
    }|ConvertTo-Json -Depth 6
    return
}
$hrid = 'Etch.Plugin'
$guid = '6730802B-2CEF-45F0-AF88-4D9092A6F00A'
$versionGuid = '093639B4-EB20-47AE-97C3-B5BBA6C66B22'
if (-not $BuildOutput) {
    # The build compiles for the .NET runtime of the Altium it targets (net10.0-windows against 26.12): take the newest build folder.
    $releaseBin = Join-Path $SourceRoot 'native\managed-plugin\src\Etch.Plugin\bin\Release'
    $built = @(Get-ChildItem -LiteralPath $releaseBin -Directory -Filter 'net*-windows' -ErrorAction SilentlyContinue | Where-Object { Test-Path -LiteralPath (Join-Path $_.FullName 'Etch.Plugin.dll') } | Sort-Object { (Get-Item -LiteralPath (Join-Path $_.FullName 'Etch.Plugin.dll')).LastWriteTimeUtc } -Descending)
    $BuildOutput = if ($built.Count -gt 0) { $built[0].FullName } else { Join-Path $releaseBin 'net8.0-windows' }
}
if($AltiumExtensionRoot){$registry=Get-Item -LiteralPath (Join-Path $AltiumExtensionRoot 'ExtensionsRegistry.xml') -ErrorAction Stop}
else{
    $candidates=@(Get-ChildItem -LiteralPath 'C:\ProgramData\Altium' -Filter ExtensionsRegistry.xml -File -Recurse |
        Where-Object { $_.FullName -notmatch '_Security' -and (Test-Path -LiteralPath (Join-Path $_.Directory.FullName 'IPC Footprint Generator\FootprintWizard.dll')) })
    if($candidates.Count-ne 1){throw "Expected exactly one active Altium extension registry containing IPC Footprint Generator; found $($candidates.Count). Supply -AltiumExtensionRoot explicitly."}
    $registry=$candidates[0]
}
if(($Previous -or $Unpin) -and -not $InstanceId){throw '-Previous and -Unpin go with -InstanceId.'}
if($Previous -and $Unpin){throw 'Use -Previous or -Unpin, not both.'}
# Per-instance host pins need pin-aware builds on both sides. The registered (shared) Etch.Plugin.dll loads the pin, the
# pinned build runs next to it, and an older build (1.8.4 and before) does neither: it ignores pins, and pinned it
# breaks the single-host lookups. "Pin-aware" = the build carries the failed-pinned-start release hook (the loader and
# the active-host rule came with it). All three checks run before anything (ACLs included) is changed.
function Test-EtchHostReadsPins([string]$Dll){[Text.Encoding]::ASCII.GetString([IO.File]::ReadAllBytes($Dll)).Contains('AbandonFailedStart')}
function Assert-EtchRegisteredHostReadsPins{
    $items=@(([xml][IO.File]::ReadAllText($registry.FullName)).Extensions.Item|Where-Object{$_.HRID -eq $hrid}|ForEach-Object{"$($_.Path)"})
    if($items.Count -ne 1){throw "No single registered $hrid release in $($registry.FullName); no pin was written."}
    $dll=Join-Path $items[0] "$hrid.dll"
    if(-not(Test-Path -LiteralPath $dll -PathType Leaf)){throw "The registered $hrid release $($items[0]) has no $hrid.dll; no pin was written."}
    if(-not(Test-EtchHostReadsPins $dll)){throw "The registered shared host build $($items[0]) predates per-instance host pins and would ignore a pin; do one shared install of a pin-aware build first. No pin was written."}
}
$hostSource=Join-Path $BuildOutput "$hrid.dll"
if(-not $Previous -and -not $Unpin -and (Test-Path -LiteralPath $hostSource -PathType Leaf)){
    if($InstanceId){
        if(-not(Test-EtchHostReadsPins $hostSource)){throw "The build to pin ($hostSource) predates per-instance host pins: pinned next to the registered build it would break the host lookups. Pin a pin-aware build; nothing was changed."}
        Assert-EtchRegisteredHostReadsPins
    } else {
        $pinned=@(Get-ChildItem -LiteralPath (Join-Path $programDataEtch 'host-pins') -Filter '*.json' -File -ErrorAction SilentlyContinue|Where-Object{$_.BaseName -notmatch '\.'}|ForEach-Object BaseName)
        if($pinned.Count -and -not(Test-EtchHostReadsPins $hostSource)){throw "Instance(s) $($pinned -join ', ') have a host pin, and this build predates per-instance host pins: as the shared build it would silently drop every pin. Unpin them first (install -InstanceId <id> -Unpin) or install a pin-aware build. Nothing was changed."}
    }
}
# A shared install switches the one registry entry every instance loads at start: all Altium processes must be closed.
# A per-instance install (-InstanceId) never touches the registry, so the other instances keep running.
if (-not $InstanceId -and (Get-Process -Name X2 -ErrorAction SilentlyContinue)) { throw 'Close Altium before installing the managed plugin.' }
# The runtime user first (refuses before any change), then the two roots, before anything is written below them.
$RuntimeUser=Resolve-EtchRuntimeUser $RuntimeUser
$null=Protect-EtchTree -Root $programDataEtch -RuntimeUser $RuntimeUser -UserRights RX -Keep @('Plugin') -Writable @('provider-assets')
$null=Protect-EtchTree -Root $DataRoot -RuntimeUser $RuntimeUser -UserRights M
if($InstanceId){
    # Host pin paths: the same as HostPinCore (PinRoot, BuildRoot, PinPath); both below the admin-only %ProgramData%\Etch.
    $pinRoot=Join-Path $programDataEtch 'host-pins'
    $buildRoot=Join-Path $programDataEtch 'host-builds'
    $pinPath=Join-Path $pinRoot "$InstanceId.json"
    $previousPinPath=Join-Path $pinRoot "$InstanceId.previous.json"
    $instanceConfigRoot=if($InstanceId -eq 'default'){Join-Path $programDataEtch 'Plugin'}else{Join-Path $programDataEtch "Plugin\instances\$InstanceId"}
    if(-not(Test-Path -LiteralPath (Join-Path $instanceConfigRoot 'server.json') -PathType Leaf)){throw "Instance '$InstanceId' has no server.json in $instanceConfigRoot; nothing was written."}
    if(-not $PSBoundParameters.ContainsKey('ReceiptPath')){$ReceiptPath=Join-Path $programDataEtch "receipts\host-pin-$InstanceId.json"}
    $null=New-EtchDirectoryNoLink $pinRoot
    $null=New-EtchDirectoryNoLink $buildRoot
    function Read-EtchHostPin([string]$Path){
        if($null -eq (Get-EtchPathAttributes $Path)){return $null}
        $null=Assert-EtchNoLink $Path
        $bytes=[IO.File]::ReadAllBytes($Path)
        try{
            $value=[Text.Encoding]::UTF8.GetString($bytes)|ConvertFrom-Json
            if($value.schema -ne 'org.etch.host-pin' -or $value.instance_id -ne $InstanceId -or "$($value.release_id)" -notmatch '^[A-Za-z0-9_.-]{1,96}$'){throw "it is not a host pin of instance '$InstanceId'"}
        }catch{
            # An unreadable pin never blocks the repair (a fresh install, -Previous or -Unpin): it is treated as absent
            # and set aside only at the commit point (Move-EtchBadHostPins), so a refusal before it leaves it in place.
            $script:badPins+=@([pscustomobject]@{path=$Path;reason=$_.Exception.Message})
            return $null
        }
        [pscustomobject]@{bytes=$bytes;release_id="$($value.release_id)"}
    }
    # Right before the pin changes: each unreadable pin moves to <name>.bad-<utc>.json (one name per file and run, so a
    # second one never replaces the first; never read by the loader: ids have no dot) and is listed in the receipt.
    function Move-EtchBadHostPins{
        $stamp=(Get-Date).ToUniversalTime().ToString('yyyyMMddTHHmmssfffZ')
        foreach($bad in $script:badPins){
            $to=Join-Path $pinRoot "$([IO.Path]::GetFileNameWithoutExtension($bad.path)).bad-$stamp.json"
            $null=Move-EtchFileNoFollow $bad.path $to
            $script:setAsidePins+=@("$([IO.Path]::GetFileName($bad.path)) -> $([IO.Path]::GetFileName($to)): $($bad.reason)")
        }
        $script:badPins=@()
    }
    # The instance's staged worker (worker\current) always matches its host build: written from the same folder.
    function Write-EtchInstanceWorker([string]$From){
        $current=Join-Path $instanceConfigRoot 'worker\current'
        foreach($name in @('Etch.Worker.dll','Etch.ProviderData.dll','Etch.Worker.pdb')){
            $file=Join-Path $From $name
            if(Test-Path -LiteralPath $file -PathType Leaf){$null=Copy-EtchFileNoFollow $file (Join-Path $current $name)}
        }
    }
    # Back on the shared build: a named instance's staged worker would outrank the worker next to the registered build
    # (also after the NEXT shared install: old worker on a new host), so it is removed and the host's own worker runs.
    # The default instance's worker\current is the shared one every shared install writes: it gets the registered worker.
    function Get-EtchRegisteredRelease{
        $registered=@(([xml][IO.File]::ReadAllText($registry.FullName)).Extensions.Item|Where-Object{$_.HRID -eq $hrid}|ForEach-Object{"$($_.Path)"})
        if($registered.Count -ne 1 -or -not(Test-Path -LiteralPath (Join-Path $registered[0] 'Etch.Worker.dll'))){throw "No single registered $hrid release with a worker in $($registry.FullName); the pin was kept."}
        $registered[0]
    }
    function Reset-EtchInstanceWorker([string]$Registered){
        if($InstanceId -eq 'default'){Write-EtchInstanceWorker $Registered;return}
        $current=Join-Path $instanceConfigRoot 'worker\current'
        if($null -eq (Get-EtchPathAttributes $current)){return}
        $null=Assert-EtchNoLink $current
        foreach($name in @('Etch.Worker.dll','Etch.ProviderData.dll','Etch.Worker.pdb')){
            $file=Join-Path $current $name
            if($null -ne (Get-EtchPathAttributes $file)){Remove-Item -LiteralPath $file -Force}
        }
    }
    function Write-EtchHostPinReceipt([string]$Action,[string]$Release,[string]$Before){
        $receipt=[ordered]@{schema='org.etch.host-pin-install';version='1.0.0';status=$Action;installed_utc=(Get-Date).ToUniversalTime().ToString('o')
            instance_id=$InstanceId;release_id=$Release;previous_release_id=$Before;pin_path=$pinPath;registry_changed=$false
            build_folder=$(if($Release){Join-Path $buildRoot $Release}else{$null});runtime_user=$RuntimeUser;set_aside_pins=@($script:setAsidePins)}
        $null=Write-EtchTextNoFollow $ReceiptPath ($receipt|ConvertTo-Json -Depth 6)
        $receipt|ConvertTo-Json -Depth 6
    }
    $script:setAsidePins=@();$script:badPins=@()
    $currentPin=Read-EtchHostPin $pinPath
    if($Previous -or $Unpin){
        $previousPin=if($Previous){Read-EtchHostPin $previousPinPath}else{$null}
        if($previousPin){
            Assert-EtchRegisteredHostReadsPins
            if($null -eq (Get-EtchPathAttributes (Join-Path $buildRoot $previousPin.release_id))){throw "The previous host build $($previousPin.release_id) is gone from $buildRoot; nothing was changed."}
            $restoredHost=Join-Path (Join-Path $buildRoot $previousPin.release_id) "$hrid.dll"
            if(-not(Test-Path -LiteralPath $restoredHost -PathType Leaf) -or -not(Test-EtchHostReadsPins $restoredHost)){throw "The previous host build $($previousPin.release_id) has no pin-aware $hrid.dll (it predates per-instance host pins or is incomplete): pinned it would break the host lookups. Nothing was changed."}
            Move-EtchBadHostPins
            # A swap: running -Previous again returns to the pin replaced now.
            if($currentPin){$null=Write-EtchFileNoFollow $previousPinPath $currentPin.bytes}else{Remove-Item -LiteralPath $previousPinPath -Force}
            $null=Write-EtchFileNoFollow $pinPath $previousPin.bytes
            Write-EtchInstanceWorker (Join-Path $buildRoot $previousPin.release_id)
            return Write-EtchHostPinReceipt 'restored' $previousPin.release_id $(if($currentPin){$currentPin.release_id}else{$null})
        }
        if(-not $currentPin){
            # Only an unreadable pin was there: setting it aside already put the instance back on the shared build.
            if($script:badPins.Count){$registered=Get-EtchRegisteredRelease;Move-EtchBadHostPins;Reset-EtchInstanceWorker $registered;return Write-EtchHostPinReceipt 'unpinned' $null $null}
            throw "Instance '$InstanceId' has $(if($Unpin){'no host pin'}else{'neither a host pin nor a previous one'}): it already runs the shared build."
        }
        # No previous pin: back to the shared (registered) build; the removed pin becomes the previous one.
        $registered=Get-EtchRegisteredRelease
        Move-EtchBadHostPins
        $null=Write-EtchFileNoFollow $previousPinPath $currentPin.bytes
        Remove-Item -LiteralPath $pinPath -Force
        Reset-EtchInstanceWorker $registered
        return Write-EtchHostPinReceipt 'unpinned' $null $currentPin.release_id
    }
}
$dllSource=$hostSource
if(-not (Test-Path -LiteralPath $dllSource)){throw "Managed extension DLL not found: $dllSource"}
$workerSource=Join-Path $BuildOutput 'Etch.Worker.dll'
if(-not (Test-Path -LiteralPath $workerSource)){throw "Reloadable worker DLL not found: $workerSource"}
$providerSource=Join-Path $BuildOutput 'Etch.ProviderData.dll'
if(-not (Test-Path -LiteralPath $providerSource)){throw "Provider data-plane DLL not found: $providerSource"}
$dialogPolicySource=Join-Path $SourceRoot 'config\dialog-policy-registry.json'
$dismissScriptSource=Join-Path $SourceRoot 'windows\dismiss-altium-dialog.ps1'
if(-not(Test-Path -LiteralPath $dismissScriptSource)){throw "Dialog recovery helper not found: $dismissScriptSource"}
if(-not(Test-Path -LiteralPath $dialogPolicySource)){throw "Versioned dialog-policy registry not found: $dialogPolicySource"}
$dllHash=(Get-FileHash -Algorithm SHA256 -LiteralPath $dllSource).Hash.ToLowerInvariant()
if($ExpectedDllSha256 -and $dllHash -ne $ExpectedDllSha256.ToLowerInvariant()){throw "DLL hash mismatch: expected $ExpectedDllSha256 actual $dllHash"}
if(-not $ReleaseId){$ReleaseId="$(Get-Date -Format 'yyyyMMdd-HHmmss')-$($dllHash.Substring(0,12))"}
if($ReleaseId -notmatch '^[A-Za-z0-9_.-]{1,96}$'){throw 'ReleaseId contains unsupported characters.'}
if($InstanceId){
    Assert-EtchRegisteredHostReadsPins
    $providerHash=(Get-FileHash -Algorithm SHA256 -LiteralPath $providerSource).Hash.ToLowerInvariant()
    $folder=Join-Path $buildRoot $ReleaseId
    $files=[ordered]@{'Etch.Plugin.dll'=$dllSource;'Etch.Worker.dll'=$workerSource;'Etch.ProviderData.dll'=$providerSource
        'dialog-policy-registry.json'=$dialogPolicySource;'dismiss-altium-dialog.ps1'=$dismissScriptSource
        "$hrid.ins"=(Join-Path $SourceRoot "native\managed-plugin\manifest\$hrid.ins");"$hrid.rcs"=(Join-Path $SourceRoot "native\managed-plugin\manifest\$hrid.rcs")}
    $workerPdb=Join-Path $BuildOutput 'Etch.Worker.pdb'
    if(Test-Path -LiteralPath $workerPdb){$files['Etch.Worker.pdb']=$workerPdb}
    if($null -ne (Get-EtchPathAttributes $folder)){
        # Build folders are immutable: the same release may be pinned for a second instance, never rewritten.
        $null=Assert-EtchNoLink $folder
        foreach($pair in @(@('Etch.Plugin.dll',$dllHash),@('Etch.ProviderData.dll',$providerHash))){
            $have=Join-Path $folder $pair[0]
            if(-not(Test-Path -LiteralPath $have) -or (Get-FileHash -Algorithm SHA256 -LiteralPath $have).Hash.ToLowerInvariant() -ne $pair[1]){throw "Immutable host build $folder exists with a different $($pair[0]); use another -ReleaseId."}
        }
    } else {
        $null=New-EtchDirectoryNoLink $folder
        try{foreach($entry in $files.GetEnumerator()){$null=Copy-EtchFileNoFollow $entry.Value (Join-Path $folder $entry.Key)}}
        catch{Remove-Item -LiteralPath $folder -Recurse -Force -ErrorAction SilentlyContinue;throw}
    }
    foreach($pair in @(@('Etch.Plugin.dll',$dllHash),@('Etch.ProviderData.dll',$providerHash))){
        if((Get-FileHash -Algorithm SHA256 -LiteralPath (Join-Path $folder $pair[0])).Hash.ToLowerInvariant() -ne $pair[1]){throw "Copied $($pair[0]) in $folder does not match its source; the pin was not written."}
    }
    $pin=[ordered]@{schema='org.etch.host-pin';version='1.0.0';instance_id=$InstanceId;release_id=$ReleaseId;host_sha256=$dllHash;provider_sha256=$providerHash;installed_utc=(Get-Date).ToUniversalTime().ToString('o')}
    Move-EtchBadHostPins
    if($currentPin){$null=Write-EtchFileNoFollow $previousPinPath $currentPin.bytes}
    $null=Write-EtchTextNoFollow $pinPath ($pin|ConvertTo-Json)
    Write-EtchInstanceWorker $folder
    return Write-EtchHostPinReceipt 'installed' $ReleaseId $(if($currentPin){$currentPin.release_id}else{$null})
}
$extensionRoot = Join-Path (Join-Path $registry.Directory.FullName "$hrid-releases") $ReleaseId
$backupRoot = Join-Path $programDataEtch 'backups\managed-plugin'
$stamp = Get-Date -Format 'yyyyMMdd-HHmmssfff'
$backup = Join-Path $backupRoot "ExtensionsRegistry-$stamp.xml"
$null = Copy-EtchFileNoFollow $registry.FullName $backup
$created = $false
try {
    $xml = [System.Xml.XmlDocument]::new()
    $xml.PreserveWhitespace = $false
    $xml.Load($registry.FullName)
    @($xml.Extensions.Item) | Where-Object { $_.HRID -eq $hrid } | ForEach-Object {
        [void]$xml.Extensions.RemoveChild($_)
    }
    if (Test-Path -LiteralPath $extensionRoot) { throw "Immutable release already exists: $extensionRoot" }
    New-Item -ItemType Directory -Force -Path $extensionRoot | Out-Null
    Copy-Item -LiteralPath $dllSource -Destination $extensionRoot
    Copy-Item -LiteralPath $workerSource -Destination $extensionRoot
    Copy-Item -LiteralPath $providerSource -Destination $extensionRoot
    Copy-Item -LiteralPath $dialogPolicySource -Destination (Join-Path $extensionRoot 'dialog-policy-registry.json')
    Copy-Item -LiteralPath $dismissScriptSource -Destination (Join-Path $extensionRoot 'dismiss-altium-dialog.ps1')
    $workerPdb=Join-Path $BuildOutput 'Etch.Worker.pdb'
    if(Test-Path -LiteralPath $workerPdb){Copy-Item -LiteralPath $workerPdb -Destination $extensionRoot}
    Copy-Item -LiteralPath (Join-Path $SourceRoot "native\managed-plugin\manifest\$hrid.ins") -Destination $extensionRoot
    Copy-Item -LiteralPath (Join-Path $SourceRoot "native\managed-plugin\manifest\$hrid.rcs") -Destination $extensionRoot

    $item = $xml.CreateElement('Item')
    $item.SetAttribute('HRID', $hrid); $item.SetAttribute('Guid', $guid)
    $fields = [ordered]@{
        Path=$extensionRoot; Status='0'; VaultGuid=''; CreatedBy='etch';
        CategoryGuid='B961F669-1755-4BD0-8C77-53C8BDA2AA50'; CategoryName=''; ReadMe=''; Help=''; Requirements='';
        Title='etch'; ShortDescription='Native in-process Altium automation API.';
        LongDescription='Fail-contained managed HTTP automation extension loaded directly by Altium.';
        SmallImage=''; LargeImage=''; Version=[Diagnostics.FileVersionInfo]::GetVersionInfo($dllSource).FileVersion; VersionGuid=$versionGuid;
        ReleasedDate='0'; ReleaseNotes=''; DateInstalled='0'
    }
    foreach ($entry in $fields.GetEnumerator()) {
        $node = $xml.CreateElement($entry.Key); $node.InnerText = $entry.Value; [void]$item.AppendChild($node)
    }
    $platform = $xml.CreateElement('PlatformVersions')
    foreach ($name in @('DXP','EDP','MaxDXP','MaxEDP')) {
        $buildNumber = switch ($name) { 'DXP' {'1.0.16.63'} 'EDP' {'10.0.16.63'} default {'0.0.0.0'} }
        $node = $xml.CreateElement($name); $node.SetAttribute('BuildNumber', $buildNumber); [void]$platform.AppendChild($node)
    }
    [void]$item.AppendChild($platform); [void]$xml.Extensions.AppendChild($item)
    $settings = [System.Xml.XmlWriterSettings]::new(); $settings.Indent = $true; $settings.Encoding = [Text.UTF8Encoding]::new($false)
    $writer = [System.Xml.XmlWriter]::Create($registry.FullName, $settings); $xml.Save($writer); $writer.Close()
    $validation = [System.Xml.XmlDocument]::new()
    $validation.Load($registry.FullName)
    $workerCurrent=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\Plugin\worker\current'
    # The runtime user has Modify on the Plugin tree: written without following links (etch-nofollow).
    $null=Copy-EtchFileNoFollow $workerSource (Join-Path $workerCurrent 'Etch.Worker.dll')
    $null=Copy-EtchFileNoFollow $providerSource (Join-Path $workerCurrent 'Etch.ProviderData.dll')
    if(Test-Path -LiteralPath $workerPdb){$null=Copy-EtchFileNoFollow $workerPdb (Join-Path $workerCurrent 'Etch.Worker.pdb')}
    # The installer is normally elevated while Altium runs with the interactive
    # user's filtered token. Without an explicit inheritable grant, stale lease
    # files created by one process can become read-only to its successor because
    # their owner is the Administrators group. Bind the runtime tree to the
    # actual Altium identity so crash recovery can delete and replace metadata,
    # and cut it off from ProgramData's BUILTIN\Users read (server.json holds the credentials).
    $runtimeRoot=Join-Path $programDataEtch 'Plugin'
    $null=Protect-EtchConfigAcl -Root $runtimeRoot -RuntimeUser $RuntimeUser
    $created = $true
} catch {
    Copy-Item -LiteralPath $backup -Destination $registry.FullName -Force
    if (Test-Path -LiteralPath $extensionRoot) { Remove-Item -LiteralPath $extensionRoot -Recurse -Force }
    throw
}
$receipt = [ordered]@{
    schema='org.etch.altium-managed-plugin-install'; version='1.0.0'; status=$(if ($created) {'installed'} else {'failed'});
    installed_utc=(Get-Date).ToUniversalTime().ToString('o'); hrid=$hrid; extension_root=$extensionRoot;
    release_id=$ReleaseId; dll_sha256=$dllHash; registry_path=$registry.FullName; registry_backup=$backup;
    runtime_user=$RuntimeUser; runtime_root=$runtimeRoot;
    files=@(Get-ChildItem -LiteralPath $extensionRoot -File | ForEach-Object { [ordered]@{name=$_.Name; length=$_.Length; sha256=(Get-FileHash -Algorithm SHA256 -LiteralPath $_.FullName).Hash.ToLowerInvariant()} })
}
# Receipts are written without following links, wherever the caller points them (etch-nofollow).
$null = Write-EtchTextNoFollow $ReceiptPath ($receipt | ConvertTo-Json -Depth 8)
$null = Write-EtchTextNoFollow (Join-Path $HistoryRoot "$ReleaseId.json") ($receipt | ConvertTo-Json -Depth 8)
$receipt | ConvertTo-Json -Depth 8
