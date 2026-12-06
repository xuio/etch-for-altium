[CmdletBinding(SupportsShouldProcess)]
param(
    [Parameter(Mandatory=$true)][string]$ListenAddress,
    [string]$FriendlyName='etch host-only API',
    [int]$ValidYears=3,
    [string]$PublicCertificatePath='C:\Etch\certificates\etch-host-only.cer',
    [string]$ReceiptPath='C:\ProgramData\Etch\receipts\managed-api-certificate.json',
    # Create (default): a new certificate; with -Staged its .cer and receipt go to '<path>.staged' until Promote.
    # Inspect: facts of the certificate http.sys binds to ListenAddress:Port (writes nothing).
    # Reuse: rewrite the .cer and receipt from that bound certificate (status reused; no new certificate).
    # Promote: after the listener bound -Thumbprint, move the staged receipt in place and write the .cer from the store.
    # Discard: remove the staged, UNBOUND certificate -Thumbprint from LocalMachine\My and its staged files.
    # Retire: after a renewal, remove the replaced certificate -Thumbprint from LocalMachine\My; refuses one that any
    #   http.sys binding, the receipt or the public .cer names, and one not issued for ListenAddress.
    [ValidateSet('Create','Inspect','Reuse','Promote','Discard','Retire')][string]$Action='Create',
    [int]$Port=0,
    [string]$Thumbprint='',
    [ValidateSet('created','renewed')][string]$Status='created',
    [switch]$Staged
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
$address=$null
if(-not [Net.IPAddress]::TryParse($ListenAddress,[ref]$address)){throw 'ListenAddress must be an exact IP address.'}
if([Net.IPAddress]::IsLoopback($address)){throw 'Use the VM host-only adapter address, not loopback.'}
if($ValidYears -lt 1 -or $ValidYears -gt 10){throw 'ValidYears must be between 1 and 10.'}
if($Action -ne 'Create' -and ($Port -lt 1 -or $Port -gt 65535)){throw "-Action $Action needs -Port (1-65535)."}
if(@('Reuse','Promote','Discard','Retire') -contains $Action -and $Thumbprint -notmatch '^[0-9A-Fa-f]{40}$'){throw "-Action $Action needs -Thumbprint (40 hex digits)."}
$Thumbprint=$Thumbprint.ToUpperInvariant()
$stagedCertificatePath=$PublicCertificatePath+'.staged'
$stagedReceiptPath=$ReceiptPath+'.staged'
# The thumbprint http.sys binds to ip:port ('' when there is no binding). netsh labels are localised; the
# certificate hash is the only 40-hex-digit value in the output (the application ID is a braced GUID).
function Get-EtchBoundThumbprint{
    $output=& netsh http show sslcert ipport="${ListenAddress}:$Port" 2>&1|Out-String
    if($LASTEXITCODE -ne 0){return ''}
    $match=[regex]::Match($output,'(?<![0-9A-Fa-f])[0-9A-Fa-f]{40}(?![0-9A-Fa-f])')
    if($match.Success){$match.Value.ToUpperInvariant()}else{''}
}
# Every thumbprint http.sys binds on any ip:port (a renewed certificate may still serve another address or port).
function Get-EtchAllBoundThumbprints{
    $output=& netsh http show sslcert 2>&1|Out-String
    if($LASTEXITCODE -ne 0){throw 'netsh http show sslcert failed; nothing was removed.'}
    @([regex]::Matches($output,'(?<![0-9A-Fa-f])[0-9A-Fa-f]{40}(?![0-9A-Fa-f])')|ForEach-Object{$_.Value.ToUpperInvariant()})
}
function Get-EtchStoreCertificate([string]$Hash){
    if(-not $Hash){return $null}
    Get-Item -LiteralPath "Cert:\LocalMachine\My\$Hash" -ErrorAction SilentlyContinue
}
function Get-EtchIpAddresses($Certificate){
    $san=$Certificate.Extensions|Where-Object{$_.Oid.Value -eq '2.5.29.17'}|Select-Object -First 1
    if(-not $san){return @()}
    @([regex]::Matches($san.Format($false),'\b\d{1,3}(?:\.\d{1,3}){3}\b')|ForEach-Object{$_.Value})
}
function New-EtchReceipt($Certificate,[string]$State,[string]$Source){
    [ordered]@{schema='org.etch.altium-managed-api-certificate';version='1.0.0';status=$State;source=$Source;listen_address=$ListenAddress;subject=$Certificate.Subject;thumbprint=$Certificate.Thumbprint;not_before=$Certificate.NotBefore.ToUniversalTime().ToString('o');not_after=$Certificate.NotAfter.ToUniversalTime().ToString('o');public_certificate=$PublicCertificatePath;private_key_exportable=$false;store='LocalMachine/My'}
}
function Remove-EtchStagedFile([string]$Path){
    $full=Assert-EtchNoLink $Path
    if($null -ne (Get-EtchPathAttributes $full)){[IO.File]::Delete($full)}
}
function Read-EtchStagedReceipt{
    $full=Assert-EtchNoLink $stagedReceiptPath
    if($null -eq (Get-EtchPathAttributes $full)){throw "No staged certificate receipt at $full."}
    $staged=[IO.File]::ReadAllText($full)|ConvertFrom-Json
    if(([string]$staged.thumbprint).ToUpperInvariant() -ne $Thumbprint){throw "The staged receipt names $($staged.thumbprint), not $Thumbprint."}
    $staged
}
$cerType=[Security.Cryptography.X509Certificates.X509ContentType]::Cert
switch($Action){
'Inspect'{
    $bound=Get-EtchBoundThumbprint;$certificate=Get-EtchStoreCertificate $bound
    $facts=[ordered]@{action='inspect';listen_address=$ListenAddress;port=$Port;bound_thumbprint=$bound;found=($null -ne $certificate)}
    if($certificate){
        $facts.subject=$certificate.Subject;$facts.ip_addresses=@(Get-EtchIpAddresses $certificate);$facts.has_private_key=[bool]$certificate.HasPrivateKey
        $facts.not_before=$certificate.NotBefore.ToUniversalTime().ToString('o');$facts.not_after=$certificate.NotAfter.ToUniversalTime().ToString('o')
    }
    $facts|ConvertTo-Json -Depth 6
}
'Reuse'{
    $bound=Get-EtchBoundThumbprint
    if($bound -ne $Thumbprint){throw "Refusing to reuse ${Thumbprint}: ${ListenAddress}:$Port is bound to '$bound'."}
    $certificate=Get-EtchStoreCertificate $Thumbprint
    if(-not $certificate -or -not $certificate.HasPrivateKey){throw "The bound certificate $Thumbprint is not in LocalMachine\My with its private key."}
    if($certificate.Subject -ne "CN=$ListenAddress" -and (Get-EtchIpAddresses $certificate) -notcontains $ListenAddress){throw "The bound certificate $Thumbprint is not issued for $ListenAddress."}
    if($PSCmdlet.ShouldProcess($PublicCertificatePath,"Rewrite the public certificate and receipt from the bound certificate $Thumbprint")){
        $result=New-EtchReceipt $certificate 'reused' 'listener-binding'
        $null=Write-EtchFileNoFollow $PublicCertificatePath $certificate.Export($cerType)
        $null=Write-EtchTextNoFollow $ReceiptPath ($result|ConvertTo-Json -Depth 6)
        $result|ConvertTo-Json -Depth 6
    }
}
'Promote'{
    $bound=Get-EtchBoundThumbprint
    if($bound -ne $Thumbprint){throw "Not promoting ${Thumbprint}: ${ListenAddress}:$Port is bound to '$bound'."}
    $null=Read-EtchStagedReceipt
    $certificate=Get-EtchStoreCertificate $Thumbprint
    if(-not $certificate){throw "The certificate $Thumbprint is not in LocalMachine\My."}
    if($PSCmdlet.ShouldProcess($PublicCertificatePath,"Promote the staged certificate $Thumbprint")){
        # The .cer is written from the store, never moved from the runtime-user-writable staging name.
        $null=Write-EtchFileNoFollow $PublicCertificatePath $certificate.Export($cerType)
        $null=Move-EtchFileNoFollow $stagedReceiptPath $ReceiptPath
        Remove-EtchStagedFile $stagedCertificatePath
        $result=[IO.File]::ReadAllText((Assert-EtchNoLink $ReceiptPath))|ConvertFrom-Json
        $result|Add-Member -NotePropertyName bound_thumbprint -NotePropertyValue $bound -Force
        $result|ConvertTo-Json -Depth 6
    }
}
'Discard'{
    $bound=Get-EtchBoundThumbprint
    if($bound -eq $Thumbprint){throw "Refusing to remove ${Thumbprint}: http.sys binds it to ${ListenAddress}:$Port."}
    $null=Read-EtchStagedReceipt
    if($PSCmdlet.ShouldProcess($Thumbprint,'Remove the unbound staged certificate from LocalMachine\My')){
        $certificate=Get-EtchStoreCertificate $Thumbprint
        if($certificate){Remove-Item -LiteralPath "Cert:\LocalMachine\My\$Thumbprint" -DeleteKey -ErrorAction Stop}
        Remove-EtchStagedFile $stagedCertificatePath
        Remove-EtchStagedFile $stagedReceiptPath
        [ordered]@{action='discard';thumbprint=$Thumbprint;removed=($null -ne $certificate);bound_thumbprint=$bound}|ConvertTo-Json -Depth 6
    }
}
'Retire'{
    $bound=Get-EtchBoundThumbprint
    if($bound -eq $Thumbprint){throw "Refusing to retire ${Thumbprint}: http.sys binds it to ${ListenAddress}:$Port."}
    if((Get-EtchAllBoundThumbprints) -contains $Thumbprint){throw "Refusing to retire ${Thumbprint}: http.sys still binds it to another address or port."}
    $current=''
    $receiptFull=Assert-EtchNoLink $ReceiptPath
    if($null -ne (Get-EtchPathAttributes $receiptFull)){$current=([string]([IO.File]::ReadAllText($receiptFull)|ConvertFrom-Json).thumbprint).ToUpperInvariant()}
    if($current -eq $Thumbprint){throw "Refusing to retire ${Thumbprint}: the receipt names it as the current certificate."}
    $publicFull=Assert-EtchNoLink $PublicCertificatePath
    if($null -ne (Get-EtchPathAttributes $publicFull) -and ([Security.Cryptography.X509Certificates.X509Certificate2]::new([IO.File]::ReadAllBytes($publicFull))).Thumbprint -eq $Thumbprint){throw "Refusing to retire ${Thumbprint}: $publicFull is that certificate."}
    $certificate=Get-EtchStoreCertificate $Thumbprint
    if($certificate -and $certificate.Subject -ne "CN=$ListenAddress" -and (Get-EtchIpAddresses $certificate) -notcontains $ListenAddress){throw "Refusing to retire ${Thumbprint}: it is not issued for $ListenAddress."}
    if($PSCmdlet.ShouldProcess($Thumbprint,'Remove the replaced, unbound certificate from LocalMachine\My')){
        if($certificate){Remove-Item -LiteralPath "Cert:\LocalMachine\My\$Thumbprint" -DeleteKey -ErrorAction Stop}
        [ordered]@{action='retire';thumbprint=$Thumbprint;removed=($null -ne $certificate);bound_thumbprint=$bound;current_thumbprint=$current}|ConvertTo-Json -Depth 6
    }
}
default{
    $subject="CN=$ListenAddress"
    $san="2.5.29.17={text}ipaddress=$ListenAddress"
    if($PSCmdlet.ShouldProcess($subject,'Create a non-exportable machine TLS certificate')){
        $certificate=New-SelfSignedCertificate -Subject $subject -FriendlyName $FriendlyName -CertStoreLocation 'Cert:\LocalMachine\My' -KeyAlgorithm RSA -KeyLength 3072 -HashAlgorithm SHA256 -KeyExportPolicy NonExportable -KeyUsage DigitalSignature,KeyEncipherment -TextExtension @($san,'2.5.29.37={text}1.3.6.1.5.5.7.3.1') -NotAfter (Get-Date).AddYears($ValidYears)
        # Elevated: both files are written without following links (etch-nofollow), from the certificate bytes.
        # -Staged keeps the current .cer and receipt: the new ones wait under '.staged' until Promote.
        $certificateTarget=$PublicCertificatePath;$receiptTarget=$ReceiptPath
        if($Staged){$certificateTarget=$stagedCertificatePath;$receiptTarget=$stagedReceiptPath}
        $null=Write-EtchFileNoFollow $certificateTarget $certificate.Export($cerType)
        $result=New-EtchReceipt $certificate $Status 'created'
        $null=Write-EtchTextNoFollow $receiptTarget ($result|ConvertTo-Json -Depth 6)
        if($Staged){$result.staged=$true;$result.staged_certificate=$stagedCertificatePath;$result.staged_receipt=$stagedReceiptPath}
        $result|ConvertTo-Json -Depth 6
    }
}
}
