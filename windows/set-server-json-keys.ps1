[CmdletBinding()]
param(
    # One or more server.json files to change.
    [string[]]$Path = @(),
    # Every plugin config of this host: <ConfigRoot>\server.json and <ConfigRoot>\instances\<id>\server.json.
    [switch]$AllInstances,
    [string]$ConfigRoot = (Join-Path ([Environment]::GetFolderPath('CommonApplicationData')) 'Etch\Plugin'),
    # A JSON object of top-level keys to set, e.g. '{"developmentWorkerReload":true}'. Each value replaces the key's value.
    [string]$Json = '',
    # The same as a file (easier to pass over ssh than quoted JSON).
    [string]$JsonFile = '',
    # A JSON object of key renames {"oldKey": "newKey"} ("_comment" ignored): an old key's value moves to the new key
    # (an existing new key wins and the old key is dropped). `etch dev install` uses it to migrate pre-rename keys.
    [string]$RenameFile = '',
    # Without -Apply nothing is written: the planned changes are printed.
    [switch]$Apply
)
# Sets top-level keys in plugin server.json files and keeps every other key as it is. Dry run by default.
# The last stdout line is a JSON result (org.etch.server-json-keys/1). Values of secret-looking keys are never printed.
# Changes take effect when the plugin next reads server.json; keys read at start need an Altium restart.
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
# Windows PowerShell 5.1 serialises arrays as {"value":[...],"Count":n} through this ETS type data.
Remove-TypeData System.Array -ErrorAction SilentlyContinue

function Convert-Node($Value) {
    if ($null -eq $Value) { return $null }
    if ($Value -is [System.Management.Automation.PSCustomObject]) {
        foreach ($property in @($Value.PSObject.Properties)) { $property.Value = Convert-Node $property.Value }
        return $Value
    }
    if ($Value -is [System.Collections.IList] -and -not ($Value -is [string])) {
        $out = New-Object 'object[]' $Value.Count
        for ($i = 0; $i -lt $Value.Count; $i++) { $out[$i] = Convert-Node $Value[$i] }
        return , $out
    }
    return $Value
}
function Read-Json([string]$File, [string]$What) {
    try { return ((Get-Content -LiteralPath $File -Raw -Encoding UTF8) | ConvertFrom-Json) }
    catch { throw "not valid JSON: $What" }                                   # never echo parser text (secrets)
}
function Show-Value([string]$Key, $Value) {
    if ($Key -match '(?i)token|secret|hmac|password|assertion') { return '<redacted>' }
    if ($null -eq $Value) { return '<absent>' }
    return (ConvertTo-Json -InputObject $Value -Depth 32 -Compress)
}

if ($Json -and $JsonFile) { throw 'Pass -Json or -JsonFile, not both.' }
if ($JsonFile) { $keys = Read-Json $JsonFile $JsonFile }
elseif ($Json) { try { $keys = $Json | ConvertFrom-Json } catch { throw 'not valid JSON: -Json' } }
elseif (-not $RenameFile) { throw 'Pass the keys to set with -Json or -JsonFile (or renames with -RenameFile).' }
else { $keys = [pscustomobject]@{} }
if (-not ($keys -is [System.Management.Automation.PSCustomObject]) -or (@($keys.PSObject.Properties).Count -eq 0 -and -not $RenameFile)) {
    throw 'The keys to set must be a non-empty JSON object.'
}
$keys = Convert-Node $keys
$renames = @()
if ($RenameFile) {
    $renameMap = Read-Json $RenameFile $RenameFile
    $renames = @($renameMap.PSObject.Properties | Where-Object { $_.Name -ne '_comment' -and $_.Value -is [string] -and $_.Value })
    if ($renames.Count -eq 0) { throw 'The rename file must map old key names to new key names.' }
}

$files = @($Path)
if ($AllInstances) {
    $files += Join-Path $ConfigRoot 'server.json'
    $instances = Join-Path $ConfigRoot 'instances'
    if (Test-Path -LiteralPath $instances) {
        $files += @(Get-ChildItem -LiteralPath $instances -Directory | ForEach-Object { Join-Path $_.FullName 'server.json' })
    }
}
$files = @($files | Where-Object { $_ } | Select-Object -Unique)
if ($files.Count -eq 0) { throw 'No server.json selected: pass -Path or -AllInstances.' }

$results = @()
foreach ($file in $files) {
    if (-not (Test-Path -LiteralPath $file -PathType Leaf)) {
        $results += [ordered]@{ path = $file; status = 'missing'; changes = @() }
        continue
    }
    $config = Read-Json $file $file
    if (-not ($config -is [System.Management.Automation.PSCustomObject])) { throw "server.json is not a JSON object: $file" }
    $config = Convert-Node $config
    $changes = @()
    foreach ($rename in $renames) {
        $old = $config.PSObject.Properties | Where-Object { $_.Name -ceq $rename.Name } | Select-Object -First 1
        if (-not $old) { continue }
        $current = $config.PSObject.Properties | Where-Object { $_.Name -ceq $rename.Value } | Select-Object -First 1
        $config.PSObject.Properties.Remove($old.Name)
        if (-not $current) { $config | Add-Member -NotePropertyName $rename.Value -NotePropertyValue $old.Value }
        $changes += [ordered]@{ key = $rename.Value; from = ('renamed from ' + $rename.Name); to = (Show-Value $rename.Value $(if ($current) { $current.Value } else { $old.Value })) }
    }
    $droppedRoots = @()
    foreach ($key in @($keys.PSObject.Properties)) {
        $existing = $config.PSObject.Properties[$key.Name]                      # case-insensitive lookup
        $before = if ($existing) { $existing.Value } else { $null }
        $value = $key.Value
        if ($key.Name -ceq 'additionalWorkRoots' -and $null -ne $value) {
            # Site work roots fit only where this file's allowedRoots contain them: a root outside them is dropped here
            # (and reported) instead of written into an instance whose plugin would never grant it.
            $allowed = @($config.allowedRoots | Where-Object { $_ } | ForEach-Object { ([string]$_).Replace('/', '\').TrimEnd('\') })
            $kept = @()
            foreach ($root in @($value)) {
                $plain = ([string]$root).TrimEnd('\')
                $inside = $plain -notmatch '(^|\\)\.{1,2}(\\|$)' -and @($allowed | Where-Object {
                    $plain.Equals($_, [StringComparison]::OrdinalIgnoreCase) -or $plain.StartsWith($_ + '\', [StringComparison]::OrdinalIgnoreCase) }).Count -gt 0
                if ($inside) { $kept += [string]$root } else { $droppedRoots += [string]$root; Write-Host ("dropped: {0} additionalWorkRoots {1} (outside its allowedRoots)" -f $file, $root) }
            }
            $value = [object[]]$kept
        }
        $same = $existing -and $existing.Name -ceq $key.Name -and
            ((ConvertTo-Json -InputObject $before -Depth 32 -Compress) -ceq (ConvertTo-Json -InputObject $value -Depth 32 -Compress))
        if ($same) { continue }
        # The plugin matches keys case-sensitively (camelCase): replace a differently cased key.
        if ($existing) { $config.PSObject.Properties.Remove($existing.Name) }
        $config | Add-Member -NotePropertyName $key.Name -NotePropertyValue $value
        $changes += [ordered]@{ key = $key.Name; from = (Show-Value $key.Name $before); to = (Show-Value $key.Name $value) }
    }
    $status = if ($changes.Count -eq 0) { 'unchanged' } elseif ($Apply) { 'written' } else { 'planned' }
    if ($Apply -and $changes.Count -gt 0) {
        # The runtime user has Modify on the Plugin tree: a fresh temporary name, created new, and no link anywhere.
        $temporary = "$file.$([Guid]::NewGuid().ToString('N')).etch-new"
        $null = New-EtchFileNoFollow $temporary ([Text.UTF8Encoding]::new($false).GetBytes(($config | ConvertTo-Json -Depth 32)))
        $null = Assert-EtchNoLink $file
        $null = Read-Json $temporary $temporary                                 # written file parses before it replaces the original
        # Atomic swap on NTFS. A running plugin reads server.json without delete sharing, so retry briefly;
        # on final failure remove the temporary file and stop (the original is untouched).
        for ($attempt = 1; ; $attempt++) {
            try { $null = Move-EtchFileNoFollow $temporary $file; break }      # re-checks the links on every attempt
            catch [System.IO.IOException] {
                if ($attempt -ge 20) { try { [IO.File]::Delete($temporary) } catch {}; throw "server.json is in use, not replaced: $file" }
                Start-Sleep -Milliseconds 100
            }
        }
    }
    foreach ($change in $changes) { Write-Host ("{0}: {1} {2} -> {3}" -f $status, $file, $change.key, $change.to) }
    $results += [ordered]@{ path = $file; status = $status; changes = $changes; dropped_work_roots = $droppedRoots }
}
[ordered]@{ schema = 'org.etch.server-json-keys/1'; apply = [bool]$Apply; files = $results } | ConvertTo-Json -Depth 8 -Compress
