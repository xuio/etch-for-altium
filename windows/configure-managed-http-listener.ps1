[CmdletBinding(SupportsShouldProcess)]
param(
    [ValidateSet('Loopback','HostOnly')][string]$Mode='Loopback',
    [string]$ListenAddress='127.0.0.1',
    [int]$Port=8766,
    [string]$ConfigPath='C:\ProgramData\Etch\Plugin\server.json',
    [string]$FirewallRule='etch Altium API (host-only)',
    [string[]]$AllowedClientAddresses=@(),
    [string[]]$AllowedRoots=@('C:\Etch'),
    [string]$CertificateThumbprint='',
    [switch]$RequireSignedRequests,
    # Regenerate bearerToken and hmacSecret (etch setup --allow-remote ... --rotate-credentials); old connection lines stop working.
    [switch]$RotateCredentials,
    # The Windows account that runs Altium (gets the URL ACL). Default: the runtime user of the admin-protected install
    # receipt, else the only desktop user; several candidates without either are refused (never a guess).
    [string]$RuntimeUser=''
)
$ErrorActionPreference='Stop'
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
function Convert-Hex([byte[]]$Bytes) { ([BitConverter]::ToString($Bytes)-replace '-','').ToLowerInvariant() }
# server.json last and atomically: a temporary file in its folder (inherits the folder's restricted ACL), then
# a no-follow MoveFileEx rename, retried briefly while the plugin has it open; a half-written file is never read.
function Write-ConfigReplacing([string]$Path,[string]$Text){
    # The runtime user has Modify on the Plugin tree: the temporary file is created new and nothing goes through a link.
    $temporary="$Path.$([guid]::NewGuid().ToString('N')).tmp"
    try{
        $null=New-EtchFileNoFollow $temporary ([Text.UTF8Encoding]::new($false).GetBytes($Text))
        $null=Assert-EtchNoLink $Path
        for($attempt=1;;$attempt++){
            try{
                $null=Move-EtchFileNoFollow $temporary $Path                  # re-checks the links on every attempt
                break
            }catch [IO.IOException],[UnauthorizedAccessException]{if($attempt -ge 5){throw};Start-Sleep -Milliseconds (200*$attempt)}
        }
    }finally{if(Test-Path -LiteralPath $temporary){Remove-Item -LiteralPath $temporary -Force -ErrorAction SilentlyContinue}}
}
function New-SecretHex { $bytes=New-Object byte[] 32;$rng=[Security.Cryptography.RandomNumberGenerator]::Create();try{$rng.GetBytes($bytes)}finally{$rng.Dispose()};Convert-Hex $bytes }
if($Mode -eq 'Loopback'){$ListenAddress='127.0.0.1'}
# IPv6 listen addresses are not supported yet (prefix/ipport bracketing, scoped addresses); use the host's IPv4 address.
if($Mode -eq 'HostOnly' -and $ListenAddress -match ':'){throw 'HostOnly needs an IPv4 -ListenAddress; IPv6 is not supported yet.'}
# -File callers (etch setup --allow-remote) pass one comma-separated string; entries are exact IPs or CIDR blocks.
$AllowedClientAddresses=@($AllowedClientAddresses|ForEach-Object{$_ -split ','}|ForEach-Object{$_.Trim()}|Where-Object{$_})
if($Port -lt 1024 -or $Port -gt 65535){throw 'Port must be between 1024 and 65535.'}
function Resolve-ListenerUser([string]$Requested){
    if($Requested){return $Requested}
    $receiptPath=Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\receipts\managed-plugin-install.json'
    if(Test-Path -LiteralPath $receiptPath){
        $owner=(Get-Acl -LiteralPath $receiptPath).GetOwner([Security.Principal.SecurityIdentifier]).Value
        $fromReceipt=[string](Get-Content -Raw -LiteralPath $receiptPath|ConvertFrom-Json).runtime_user
        if($fromReceipt -and @('S-1-5-18','S-1-5-32-544') -contains $owner){return $fromReceipt}
    }
    $users=@(Get-Process -Name explorer -IncludeUserName -ErrorAction SilentlyContinue|Where-Object UserName|ForEach-Object UserName|Sort-Object -Unique)
    if($users.Count -ne 1){throw "Pass -RuntimeUser <DOMAIN\user>, the account that runs Altium ($(if($users.Count){'several desktop users: '+($users -join ', ')}else{'no desktop user found'}))."}
    return $users[0]
}
$user=Resolve-ListenerUser $RuntimeUser
$scheme=if($Mode -eq 'HostOnly'){'https'}else{'http'}
# A named instance (ConfigPath ...\instances\<id>\server.json) serves under /instances/<id>/ on the shared port,
# exactly as the plugin generates it; the default instance owns the root path.
$instanceDir=Split-Path -Parent ([IO.Path]::GetFullPath($ConfigPath))
$routePath=if((Split-Path -Leaf (Split-Path -Parent $instanceDir)) -eq 'instances'){"/instances/$(Split-Path -Leaf $instanceDir)/"}else{'/'}
$prefix="${scheme}://${ListenAddress}:$Port$routePath"
# HostOnly also keeps the plain loopback prefix so etch on the host itself (local mode) still reaches the plugin.
$loopbackPrefix="http://127.0.0.1:$Port$routePath"
$prefixes=if($Mode -eq 'HostOnly'){@($loopbackPrefix,$prefix)}else{@($prefix)}
if($Mode -eq 'HostOnly' -and -not $CertificateThumbprint){throw 'HostOnly mode requires -CertificateThumbprint for TLS.'}
$boundThumbprint=''
if($Mode -eq 'HostOnly' -and $AllowedClientAddresses.Count -eq 0){throw 'HostOnly mode requires one or more exact -AllowedClientAddresses.'}
if($AllowedRoots.Count -eq 0 -or @($AllowedRoots|Where-Object{[string]::IsNullOrWhiteSpace($_)}).Count -gt 0){throw 'AllowedRoots must contain explicit non-empty Windows paths.'}
# Explicit -AllowedRoots get the plugin's textual rules (AllowedRootRules; etch setup --add-root also checks the
# disk): a folder on a drive, not the drive root, no wildcards/streams, no trailing dot or space, no 8.3 short names,
# no reserved device names. The plugin refuses the WHOLE server.json if one root breaks them.
function Test-EtchAllowedRoot([string]$Root){
    if($Root -ne $Root.Trim()){return 'has leading or trailing whitespace'}
    if($Root -notmatch '^[A-Za-z]:[\\/]'){return 'is not an absolute path on a drive (C:\folder)'}
    $segments=@($Root.Substring(3) -split '[\\/]'|Where-Object{$_ -ne ''})
    if($segments.Count -eq 0){return 'is a drive root'}
    if($Root.Substring(2) -match '[:*?"<>|]'){return 'contains a wildcard, stream or reserved character'}
    foreach($segment in $segments){
        if($segment -eq '.' -or $segment -eq '..'){return "has a relative segment ($segment)"}
        if($segment -match '[. ]$'){return "has a segment ending in a dot or space ($segment)"}
        if($segment -match '~\d'){return "uses an 8.3 short name ($segment)"}
        if(($segment.Split('.')[0].TrimEnd()) -match '^(CON|PRN|AUX|NUL|COM[1-9]|LPT[1-9])$'){return "uses the reserved device name $segment"}
    }
    return $null
}
if($PSBoundParameters.ContainsKey('AllowedRoots')){
    $bad=@($AllowedRoots|ForEach-Object{$problem=Test-EtchAllowedRoot $_;if($problem){"$_ $problem"}})
    if($bad.Count -gt 0){throw "Refused -AllowedRoots: $($bad -join '; ')"}
}
$AllowedRoots=@($AllowedRoots|ForEach-Object{[IO.Path]::GetFullPath($_)}|Select-Object -Unique)
$root=Split-Path -Parent $ConfigPath
$null=New-EtchDirectoryNoLink $root
if(Test-Path -LiteralPath $ConfigPath){$config=Get-Content -LiteralPath $ConfigPath -Raw|ConvertFrom-Json}
else{$config=[pscustomobject]@{prefixes=@($prefix);bearerToken=(New-SecretHex);maxQueueDepth=128;maxRequestBytes=1048576;allowedRoots=@('C:\Etch')}}
$previousPrefixes=@(if($config -and $config.PSObject.Properties['prefixes']){@($config.prefixes)})
# Keep an existing instance's allowedRoots unless -AllowedRoots is passed explicitly.
if(-not $PSBoundParameters.ContainsKey('AllowedRoots') -and $config.PSObject.Properties['allowedRoots'] -and @($config.allowedRoots).Count -gt 0){$AllowedRoots=@($config.allowedRoots)}
# A named instance's `etch upgrade check` stages its throwaway copies under C:\Etch\canaries\instances\<id> (the
# plugin accepts self-test writes only there): add that folder when the instance's roots do not already cover it.
if($routePath -ne '/'){
    $instanceId=Split-Path -Leaf $instanceDir
    $canaryRoot="C:\Etch\canaries\instances\$instanceId"
    $covered=@($AllowedRoots|Where-Object{$canaryRoot -eq $_.TrimEnd('\') -or $canaryRoot.StartsWith($_.TrimEnd('\')+'\',[StringComparison]::OrdinalIgnoreCase)})
    if($covered.Count -eq 0){$null=New-EtchDirectoryNoLink $canaryRoot;$AllowedRoots=@($AllowedRoots)+$canaryRoot}
}
$config|Add-Member -NotePropertyName allowedRoots -NotePropertyValue $AllowedRoots -Force
$config.prefixes=@($prefixes)
$config|Add-Member -NotePropertyName allowedClientAddresses -NotePropertyValue @('127.0.0.1','::1') -Force
$config|Add-Member -NotePropertyName requireHttpsForRemote -NotePropertyValue $true -Force
$config|Add-Member -NotePropertyName replayWindowSeconds -NotePropertyValue 60 -Force
$config|Add-Member -NotePropertyName requireIdempotencyForMutations -NotePropertyValue ($Mode -eq 'HostOnly') -Force
$signed=$RequireSignedRequests.IsPresent -or $Mode -eq 'HostOnly'
$config|Add-Member -NotePropertyName requireSignedRequests -NotePropertyValue $signed -Force
if($RotateCredentials){$config|Add-Member -NotePropertyName bearerToken -NotePropertyValue (New-SecretHex) -Force}
if($signed -and ($RotateCredentials -or -not $config.PSObject.Properties['hmacSecret'] -or -not $config.hmacSecret)){$config|Add-Member -NotePropertyName hmacSecret -NotePropertyValue (New-SecretHex) -Force}
if($Mode -eq 'HostOnly'){$config.allowedClientAddresses=@(@('127.0.0.1','::1')+@($AllowedClientAddresses)|Select-Object -Unique)}else{$config.allowedClientAddresses=@('127.0.0.1','::1')}
if($PSCmdlet.ShouldProcess($ConfigPath,"Configure managed Altium listener $prefix")){
    # Network side first (URL ACLs, TLS binding, firewall; teardown for --revoke-remote --all), config last: a failure
    # here leaves the old server.json in force and never a config that names prefixes HTTP.sys refuses.
    # Add before delete: an existing URL ACL for the same user is kept, the TLS binding is added or updated in place,
    # the firewall rule is replaced by creating the new one first; stale entries are removed only after the adds.
    # The one remaining gap: a URL ACL that exists for ANOTHER user is deleted and re-added (netsh has no update).
    foreach($item in $prefixes){
        $output=& netsh http add urlacl url=$item user=$user 2>&1|Out-String
        if($LASTEXITCODE -eq 0){continue}
        $existing=& netsh http show urlacl url=$item 2>&1|Out-String
        if($existing -match [regex]::Escape("User: $user")){continue}
        & netsh http delete urlacl url=$item 2>$null|Out-Null
        $output=& netsh http add urlacl url=$item user=$user 2>&1|Out-String
        if($LASTEXITCODE -ne 0){throw "netsh http add urlacl url=$item failed ($LASTEXITCODE): $($output.Trim())"}
    }
    if($Mode -eq 'HostOnly'){
        # netsh appid only labels the binding; kept at the pre-rename plugin GUID so existing bindings stay valid.
        $appId='{E54EF96B-5A09-451F-9EC1-0261C2CBCC9D}'
        & netsh http add sslcert ipport="${ListenAddress}:$Port" certhash=$CertificateThumbprint appid=$appId certstorename=MY 2>$null|Out-Null
        if($LASTEXITCODE -ne 0){& netsh http update sslcert ipport="${ListenAddress}:$Port" certhash=$CertificateThumbprint appid=$appId certstorename=MY|Out-Null}
        if($LASTEXITCODE -ne 0){throw 'Failed to bind the TLS certificate with HTTP.sys.'}
        # Re-read the binding: netsh can return 0 and keep the old certificate. The certificate hash is the only
        # 40-hex-digit value in the (localised) output; etch setup promotes a new certificate only on a match.
        $bindingText=& netsh http show sslcert ipport="${ListenAddress}:$Port" 2>&1|Out-String
        $bindingMatch=[regex]::Match($bindingText,'(?<![0-9A-Fa-f])[0-9A-Fa-f]{40}(?![0-9A-Fa-f])')
        $boundThumbprint=if($bindingMatch.Success){$bindingMatch.Value.ToUpperInvariant()}else{''}
        if($boundThumbprint -ne $CertificateThumbprint.ToUpperInvariant()){throw "HTTP.sys binds ${ListenAddress}:$Port to '$boundThumbprint', not $CertificateThumbprint."}
        $staging="$FirewallRule (staging)"
        Get-NetFirewallRule -DisplayName $staging -ErrorAction SilentlyContinue|Remove-NetFirewallRule
        New-NetFirewallRule -DisplayName $staging -Direction Inbound -Action Allow -Protocol TCP -LocalPort $Port -LocalAddress $ListenAddress -RemoteAddress $AllowedClientAddresses -Profile Any -ErrorAction Stop|Out-Null
        Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue|Remove-NetFirewallRule
        Get-NetFirewallRule -DisplayName $staging -ErrorAction Stop|Set-NetFirewallRule -NewDisplayName $FirewallRule -ErrorAction Stop
    }else{
        Get-NetFirewallRule -DisplayName $FirewallRule -ErrorAction SilentlyContinue|Remove-NetFirewallRule
    }
    # Prefixes this config no longer serves (etch setup --revoke-remote --all): drop their URL ACL and TLS binding.
    foreach($stale in @($previousPrefixes|Where-Object{$_ -and $prefixes -notcontains $_})){
        & netsh http delete urlacl url=$stale 2>$null|Out-Null
        $uri=[Uri]$stale
        # The TLS binding is per ip:port and shared by every instance on that port: keep it while any other https
        # URL ACL on the same ip:port remains (another instance, or the default one, still serves there).
        $ipport="$($uri.Host):$($uri.Port)"
        $sharing=@((& netsh http show urlacl) -match ('Reserved URL\s*:\s*https://'+[regex]::Escape($ipport)+'/'))
        if($uri.Scheme -eq 'https' -and $sharing.Count -eq 0 -and -not ($Mode -eq 'HostOnly' -and $ipport -eq "${ListenAddress}:$Port")){& netsh http delete sslcert ipport=$ipport 2>$null|Out-Null}
    }
    Write-ConfigReplacing $ConfigPath ($config|ConvertTo-Json -Depth 6)
}
[ordered]@{mode=$Mode;prefix=$prefix;prefixes=$prefixes;removed_prefixes=@($previousPrefixes|Where-Object{$_ -and $prefixes -notcontains $_});user=$user;firewall=$(if($Mode -eq 'HostOnly'){'enabled-exact-client-allowlist'}else{'not-required'});allowed_clients=$config.allowedClientAddresses;allowed_roots=$config.allowedRoots;config=$ConfigPath;bound_thumbprint=$boundThumbprint}|ConvertTo-Json
