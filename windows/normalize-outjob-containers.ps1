[CmdletBinding()]
param(
    [Parameter(Mandatory=$true)][string]$Path,
    [string]$ReceiptPath=''
)
$ErrorActionPreference='Stop'
$lines=[Collections.Generic.List[string]]::new();Get-Content -LiteralPath $Path|ForEach-Object{$lines.Add($_)}
$media=@{};$types=@{}
foreach($line in $lines){
    if($line-match'^OutputMedium(?<i>\d+)=(?<name>.+)$'){$media[$Matches.i]=$Matches.name.Trim()}
    elseif($line-match'^OutputMedium(?<i>\d+)_Type=(?<type>.+)$'){$types[$Matches.i]=$Matches.type.Trim()}
}
$pdf=@($media.Keys|Where-Object{$types[$_]-eq'Publish'});$folder=@($media.Keys|Where-Object{$types[$_]-eq'GeneratedFiles'})
$outputs=@($lines|ForEach-Object{if($_-match'^OutputType(?<i>\d+)='){[int]$Matches.i}}|Sort-Object -Unique)
$changes=@()
foreach($output in $outputs){
    $name=(($lines|Where-Object{$_-match"^OutputName${output}="}|Select-Object -First 1)-split'=',2)[1]
    $type=(($lines|Where-Object{$_-match"^OutputType${output}="}|Select-Object -First 1)-split'=',2)[1]
    $text="$type $name"
    foreach($medium in $pdf){
        $row=$lines.FindIndex([Predicate[string]]{param($value)$value-match"^OutputEnabled${output}_OutputMedium${medium}="})
        if($row-lt 0-or [int](($lines[$row]-split'=',2)[1])-eq 0){continue}
        $fileOnly=$text-match'(?i)Gerber|NC\s*Drill|Pick\s*(and\s*)?Place|Test\s*Point|ODB|IPC[- ]?2581|STEP|Netlist|PostProcess'
        $bomWithoutTemplate=$text-match'(?i)Bill of Materials|\bBOM\b'
        if($bomWithoutTemplate){$bomWithoutTemplate=-not@($lines|Where-Object{$_-match"^Configuration${output}_Item\d+=.*(?:^|\|)TemplateFilename=[^|]+"}).Count}
        if(-not($fileOnly-or$bomWithoutTemplate)){continue}
        $lines[$row]="OutputEnabled${output}_OutputMedium${medium}=0"
        if($folder.Count-eq 1){
            $folderRow=$lines.FindIndex([Predicate[string]]{param($value)$value-match"^OutputEnabled${output}_OutputMedium$($folder[0])="})
            if($folderRow-ge 0-and[int](($lines[$folderRow]-split'=',2)[1])-eq 0){$lines[$folderRow]="OutputEnabled${output}_OutputMedium$($folder[0])=1"}
        }
        $changes+=@([ordered]@{output_index=$output;output_name=$name;from=$media[$medium];to=$(if($folder.Count-eq1){$media[$folder[0]]}else{$null});reason=$(if($fileOnly){'file-only-output'}else{'pdf-bom-template-missing'})})
    }
    $enabledForPdf=$false
    foreach($medium in $pdf){
        $row=$lines.FindIndex([Predicate[string]]{param($value)$value-match"^OutputEnabled${output}_OutputMedium${medium}="})
        if($row-ge0-and[int](($lines[$row]-split'=',2)[1])-gt0){$enabledForPdf=$true;break}
    }
    if($enabledForPdf-and$text-notmatch'(?i)PCBDrawing|Draftsman'){
        $pageRow=$lines.FindIndex([Predicate[string]]{param($value)$value-match"^PageOptions${output}="})
        if($pageRow-ge0-and$lines[$pageRow]-match'(?i)(?:^|\|)PaperKind=(?<paper>[^|]+)'){
            $before=$Matches.paper.Trim();$canonical=if($before-match'^(?<kind>A[0-6]|Letter|Legal|Tabloid)\b'){$Matches.kind}else{'A4'}
            if($before-ne$canonical){$lines[$pageRow]=$lines[$pageRow]-replace'(?i)(^|\|)PaperKind=[^|]+',"`$1PaperKind=$canonical";$changes+=@([ordered]@{output_index=$output;output_name=$name;from=$before;to=$canonical;reason='pdf-page-kind-canonicalized'})}
        }
    }
}
foreach($medium in $media.Keys){
    $mapped=@()
    foreach($output in $outputs){
        $row=$lines.FindIndex([Predicate[string]]{param($value)$value-match"^OutputEnabled${output}_OutputMedium${medium}="})
        if($row-ge0){$priority=[int](($lines[$row]-split'=',2)[1]);if($priority-gt0){$mapped+=@([ordered]@{output=$output;row=$row;priority=$priority})}}
    }
    $next=0;foreach($item in $mapped|Sort-Object priority,output){$next++;$lines[$item.row]="OutputEnabled$($item.output)_OutputMedium${medium}=$next"}
}
$lines|Set-Content -LiteralPath $Path -Encoding UTF8
$receipt=[ordered]@{schema='org.etch.altium-outjob-container-normalization';version='1.0.0';path=$Path;changes=$changes;status='pass'}
if($ReceiptPath){New-Item -ItemType Directory -Force (Split-Path -Parent $ReceiptPath)|Out-Null;$receipt|ConvertTo-Json -Depth 8|Set-Content -LiteralPath $ReceiptPath -Encoding UTF8}
$receipt|ConvertTo-Json -Depth 8
