# Offline only. Run with PowerShell 7 from the directory containing this script.
param([string]$ol = "$env:LOCALAPPDATA\Programs\Owen\Owen Logic")
$ErrorActionPreference='Stop'
$asms = foreach ($dll in @('CommandProcessor','STContext.Messages','ProgramRelayFbd.Messages','Owen.Compiling','Owen.General','ST\STLanguage','ST\StParser','ProgramRelayFBD')) { [Reflection.Assembly]::LoadFrom("$ol\$dll.dll") }

foreach ($dll in @('DomainTemplates','Owen.ProgrammableRelay','Owen.DeviceTemplates','Owen.DeviceModules','Newtonsoft.Json','Ninject','Owen.ExternalData','ST\STEditor')) { $null=[Reflection.Assembly]::LoadFrom("$ol\$dll.dll") }
$ErrorActionPreference='Stop'
$zip=[IO.Compression.ZipFile]::OpenRead((Join-Path $PSScriptRoot 'PR205_K7_GapQuality.owle'))
function Read-Entry([string]$name) {
    $reader=[IO.StreamReader]::new($zip.GetEntry($name).Open())
    try { $reader.ReadToEnd() } finally { $reader.Dispose() }
}
try {
    $project=[Text.Json.JsonDocument]::Parse([string](Read-Entry Project),[Text.Json.JsonDocumentOptions]::new())
    $details=(Read-Entry StFunctionBlocks)
} finally { $zip.Dispose() }
$opts=[Text.Json.JsonSerializerOptions]::new()
foreach ($type in $asms[7].GetExportedTypes() | Where-Object { $_.FullName -match '\.JsonConverters\.' -and $_.GetConstructors().Count -and $_.Name -ne 'ImageConverter' }) {
    $opts.Converters.Add([Activator]::CreateInstance($type))
}
$meta=[Text.Json.JsonSerializer]::Deserialize([string]$details,[ProgramRelayFBD.InfrastructureLayer.Adapters.Serialization.StoreModels.ST.FunctionBlockStoreModel[]],$opts)
$main=($project.RootElement.EnumerateObject() | Select-Object -First 1).Value.GetProperty('DocumentModel')
$script:drawing=$main.GetProperty('Elements').EnumerateArray() | Where-Object { $_.GetRawText() -match '"Name":\s*"cap_tracking"' } | Select-Object -First 1
$inst=[Text.Json.JsonSerializer]::Deserialize($script:drawing.GetRawText(),[ProgramRelayFBD.InfrastructureLayer.Adapters.Serialization.StoreModels.Elements.StFunctionBlockElementStoreModel],$opts)
$links=[Text.Json.JsonSerializer]::Deserialize($main.GetProperty('ConnectorModels').GetRawText(),[ProgramRelayFBD.InfrastructureLayer.Adapters.Serialization.StoreModels.Connectors.BaseConnectorStoreModel[]],$opts)
"OWEN project: $($meta.Count) ST types, $($inst.Name), $($inst.ElementBlockStoreModel.ElementModel.Ports.Count) pins, $($links.Count) links"

$elements = @{}
foreach($t in $asms[7].GetExportedTypes() | Where-Object { [ProgramRelayFBD.InfrastructureLayer.Adapters.Serialization.BaseElementStoreModel].IsAssignableFrom($_) -and !$_.IsAbstract }) {
    $id=[int][Activator]::CreateInstance($t).Discriminator
    $elements[$id]=$t
}
$elemCount=0
foreach ($item in $main.GetProperty('Elements').EnumerateArray()) {
    $dtype=$elements[$item.GetProperty('Discriminator').GetInt32()]
    $element=[Text.Json.JsonSerializer]::Deserialize($item.GetRawText(),$dtype,$opts)
    $elemCount++
}
"Parsed $elemCount drawing elements"
$varsST=[Text.Json.JsonSerializer]::Deserialize($main.GetProperty('Variables').GetRawText(),[ProgramRelayFBD.InfrastructureLayer.Adapters.Serialization.StoreModels.Variables.BaseVariableStoreModel[]],$opts)
$projSettings=($project.RootElement.EnumerateObject() | Select-Object -First 1).Value.GetProperty('ProjectSettingModels')
$settingsST=[Text.Json.JsonSerializer]::Deserialize($projSettings.GetRawText(),[ProgramRelayFBD.InfrastructureLayer.Adapters.Serialization.StoreModels.ProjectSettings.BaseProjectSettingStoreModel[]],$opts)
"Variables: $($varsST.Length), settings: $($settingsST.Length)"
# Confirm the data path from the new Modbus variable through the ST input to K7.
$raw = ($project.RootElement.EnumerateObject() | Select-Object -First 1).Value.GetRawText() | ConvertFrom-Json -Depth 100
$register = @($raw.ProjectSettingModels[1].VariableModels | Where-Object Register -eq 16726)
if ($register.Count -ne 1 -or $register[0].DataType -ne 3) {throw 'Expected one UDINT at 16726'}
$diagram = $raw.DocumentModel
$reader = @($diagram.Elements | Where-Object VariableInfoUId -eq $register[0].UniqueId)
if ($reader.Count -ne 1 -or $reader[0].DefaultValue -ne 10) {throw 'Unexpected K7 setpoint or reader count'}
$tracking = ($diagram.Elements | Where-Object FunctionBlockUId -eq $meta[0].Id.ToString()).ElementBlockStoreModel.ElementModel
function Get-PinId($block, $name) {
    $id=($block.Ports | Where-Object Name -eq $name).UniqueId
    if (!$id) { throw "Missing $name in $($block.Title)" }
    return $id
}
function Assert-Wire($sourcePort,$targetPort) {
    $wires=@($diagram.ConnectorModels.ConnectorModel | Where-Object ToPortUId -eq $targetPort)
    if ($wires.Count -ne 1 -or $wires[0].FromPortUId -ne $sourcePort) {throw "Missing or incorrect wire for $targetPort"}
}
if ($meta[0].InputNames[14] -ne 'photo_pulse_ms' -or $meta[0].OutputNames[0] -ne 'photo_signal') {throw 'Unexpected K7 pin names'}
Assert-Wire (Get-PinId $reader[0].ElementModel 'Output') (Get-PinId $tracking 'Input14')
$photoNodes=@($diagram.Elements | Where-Object { $_.ElementModel.Title -eq 'Сигнал на фотографирование' })
if ($photoNodes.Count -ne 2 -or $photoNodes[0].VariableInfoUId -ne $photoNodes[1].VariableInfoUId) {throw 'Missing K7 variable'}
$photoWrite=($photoNodes | Where-Object Discriminator -eq 7).ElementModel
$photoRead=($photoNodes | Where-Object Discriminator -eq 1).ElementModel
$k7=($diagram.Elements | Where-Object { $_.ElementModel.Title -eq 'K7' }).ElementModel
Assert-Wire (Get-PinId $tracking 'Output0') (Get-PinId $photoWrite 'Input')
Assert-Wire (Get-PinId $photoRead 'Output') (Get-PinId $k7 'Input0')
"Verified 16726 -> cap_tracking -> K7"
# Check the actual register addresses, direction and reset path in this drawing.
function Get-RegisterBlock([int]$address,[int]$kind) {
    $items=@($raw.ProjectSettingModels[1].VariableModels | Where-Object Register -eq $address)
    if ($items.Count -ne 1 -or $items[0].DataType -ne 3) {throw "Expected one UDINT at $address"}
    $nodes=@($diagram.Elements | Where-Object { $_.VariableInfoUId -eq $items[0].UniqueId -and $_.Discriminator -eq $kind })
    if ($nodes.Count -ne 1) {throw "Missing or ambiguous wiring at $address"}
    return $nodes[0].ElementModel
}
Assert-Wire (Get-PinId (Get-RegisterBlock 16465 33) 'Output') (Get-PinId $tracking 'Input8')
Assert-Wire (Get-PinId $tracking 'Output23') (Get-PinId (Get-RegisterBlock 16718 34) 'Input')
Assert-Wire (Get-PinId $tracking 'Output25') (Get-PinId (Get-RegisterBlock 16722 34) 'Input')
Assert-Wire (Get-PinId $tracking 'Output6') (Get-PinId (Get-RegisterBlock 16708 34) 'Input')
$resetPin=Get-PinId (Get-RegisterBlock 16465 34) 'Input'
$resetSource=($diagram.ConnectorModels.ConnectorModel | Where-Object ToPortUId -eq $resetPin).FromPortUId
$zero=@($diagram.Elements | Where-Object { $_.Discriminator -eq 29 -and $_.Value -eq 0 -and $resetSource -in $_.ElementModel.Ports.UniqueId })
if ($zero.Count -ne 1) {throw 'Expected zero reset at 16465'}
Assert-Wire (Get-PinId $zero[0].ElementModel 'Output0') $resetPin
"Verified quality input and reset at 16465, phase 16718, photos 16722 and timeout counter 16708"


$source=$meta[0].SourceCode
if ($meta[0].Id -ne $inst.FunctionBlockUId -or $meta[0].LastModificationId -ne $inst.LastModificationId) {throw 'Inconsistent FB instance'}
if ($source.Replace("`r","") -cne [IO.File]::ReadAllText((Join-Path $PSScriptRoot 'cap_tracking.st')).Replace("`r","")){throw 'ST source differs from project'}
$analyzers = $asms[5].GetExportedTypes() | Where-Object { !$_.IsAbstract -and [Owen.STLanguage.Domain.Analyzers.IExpressionAnalizer].IsAssignableFrom($_) } | ForEach-Object { [Activator]::CreateInstance($_) }
$units = [Owen.STLanguage.Infrastructure.Adapters.Compilation.CompilationUnitsRepository]::new($null)
$envST = [Owen.STLanguage.Domain.ProgramEnvironment]::new([Owen.STLanguage.Domain.SyntaxTree.Variable[]]@(),$null,$asms[5].GetType('Owen.STLanguage.Domain.Compilation.PredefinedInlineFunctionsManager')::PredefinedFunctions,[Owen.STLanguage.Domain.SystemConstant[]]@(),'root')
$static = [Owen.STLanguage.Domain.Analyzers.StaticAnalyzer]::new([Owen.STLanguage.Domain.Analyzers.IExpressionAnalizer[]]$analyzers,$envST,$units)
$parser=[Owen.STLanguage.Domain.ParseService]::new($static)
$loader = [Activator]::CreateInstance($asms[7].GetType("ProgramRelayFBD.InfrastructureLayer.Adapters.ST.SystemFunctionBlockSourceLoader"))
$tp = $loader.LoadAll() | Where-Object Name -eq 'SYS.TP'
$sys = [Owen.STLanguage.Domain.InitializeSystemComponentsService]::new($parser)
$tpDoc = [Owen.STLanguage.Domain.UserSourceDocument]::new($tp.SourceCode,$tp.Name,$tp.Name)
$trees = $sys.InitializeFunctionBlocks([Owen.STLanguage.Domain.UserSourceDocument[]]@($tpDoc))
foreach ($tree in $trees) {
    $sym = [Owen.STLanguage.Domain.SyntaxTree.Symbols.SymbolAnalyzer]::new().SelectSymbolsFromTree($tree)
    $sysUnit = [Owen.STLanguage.Domain.Compilation.CompilationUnit]::AsSystemFunctionBlock($tree,$sym)
    $units.Store($sysUnit)
    $envST.AddFunctionBlockToScope($units.LoadFunctionBlockBySourceFileId($sysUnit.SourceFileId))
}
$ast=$parser.ParseSourceCode($source,'cap_tracking')
$issues = @($static.AnalizeTree($ast))
"Trees: $($ast.RootNodes.Count), analyzers: $($analyzers.Count), parse errors: $($ast.Errors.Count), static errors: $($issues.Count)"
$issues + @($ast.Errors) | Select-Object -First 4 | Format-List *

if ($ast.Errors.Count -or $issues.Count) {throw 'ST errors'}
$buildST=[Owen.STLanguage.Application.BuildSyntaxTreeService]::new($static)
$stTree=$buildST.BuildTree($source,'cap_tracking',$envST)
$an=[Owen.STLanguage.Application.AnalizeSyntaxTreeService]::new($static)
$an.Analize($stTree)
"tree errors: $($stTree.Errors.Count)"
$stTree.Errors | Select-Object -First 4 | Format-List *

if ($stTree.Errors.Count) {throw 'ST tree errors'}
$symbols=[Owen.STLanguage.Domain.SyntaxTree.Symbols.SymbolAnalyzer]::new().SelectSymbolsFromTree($stTree)
$unit=[Owen.STLanguage.Domain.Compilation.CompilationUnit]::FromTree($stTree,$symbols,[Owen.STLanguage.Domain.Compilation.UnitType]::FunctionBlock)
$unit.CheckDeclaration()
$units.Store($unit)
$net=[Owen.STLanguage.Infrastructure.Adapters.Compilation.ProgramNetworkRepository]::new()
$compile=[Owen.STLanguage.Application.Compilation.CompileProgramService]::new($net,$units)
$builder=[Owen.STLanguage.Infrastructure.Adapters.ProgramBuilder]::new($envST,$compile,$an,$buildST,$parser)
$result=$builder.BuildProgram($false)
"Compiled cap_tracking with SYS.TP"

if (!$result.ProgramCode) {throw 'Compilation failed'}

$template = $units.LoadFunctionBlockBySourceFileId('cap_tracking')
foreach ($field in ($template.InputVariables + $template.LocalVariables + $template.OutputVariables)) {
    $pos=[array]::IndexOf($meta[0].VariableIndexes,$field.Index)
    if ($pos -lt 0 -or $meta[0].VariableNames[$pos] -cne $field.Name) { throw "Variable mismatch $($field.Name)" }
}
foreach ($timer in $template.FunctionBlockInstances) {
    $pos=[array]::IndexOf($meta[0].FbInstanceIndexes,$timer.Index)
    if ($pos -lt 0 -or $meta[0].FbInstances[$pos].Name -cne $timer.Name) { throw "Timer mismatch $($timer.Name)" }
}
$simulator=[Owen.STLanguage.Application.Simulation.SimulateFunctionBlockService]::new($units,$builder,[Owen.STLanguage.Domain.Simulation.SimulateService]::new())
$script:cycle=0
$script:checks=0
$names=@($unit.GlobalVariables | Sort-Object Index | ForEach-Object Name)
function Reset-Tracking {
    # Separate storage for the input, local and output variables of each SYS.TP instance.
    $script:vars=[Collections.Generic.List[STContext.Messages.SimulationVariable]]::new()
    foreach($v in ($unit.GlobalVariables | Sort-Object Index)) {
        $len=if ("$($v.Type)" -eq 'bool') {1} else {4}
        $size=if($v.Name -eq 'caps'){448}else{$len}
        $script:vars.Add([STContext.Messages.SimulationVariable]::new($v.Index,1,[byte[]]::new($size),$len,'cap_tracking'))
    }
    $script:timerBase = @{}
    foreach($instance in $template.FunctionBlockInstances) {
        $id = $instance.Index
        $script:timerBase[$id] = $script:vars.Count
        [BitConverter]::GetBytes([int]$id).CopyTo($script:vars[$id].Value,0)
        foreach($v in ($sysUnit.GlobalVariables | Sort-Object Index)) {
            $len=if ("$($v.Type)" -eq 'bool') {1} else {4}
            $script:vars.Add([STContext.Messages.SimulationVariable]::new($v.Index,$id,[byte[]]::new($len),$len,'SYS.TP'))
        }
    }
}
function Invoke-Scan([uint32]$enc,[int]$edge=0,[int]$quality=0,[int]$capture=1,[int]$analysis=0,[int]$busy=0,[int]$allow=1,[int]$photo=0,[int]$eject=30,[int]$tol=0,[int]$ms=10,[int]$testMode=0,[int]$hold=0,[int]$width=10,[int]$step=1) {
    $inputs=@($edge,$enc,$photo,$tol,$eject,$tol,$capture,$analysis,$quality,$allow,$ms,$busy,$testMode,$hold,$width)
    for($i=0;$i -lt $inputs.Count;$i++){
        $v=$script:vars[$i]
        $bytes=[BitConverter]::GetBytes([uint32]$inputs[$i])
        [array]::Copy($bytes,$v.Value,$v.Value.Length)
    }
    $script:cycle+=$step
    $req=[Owen.STLanguage.Application.BoundaryObjects.SimulateFunctionBlockRequest]::new($script:vars,'cap_tracking',1,$script:cycle,[datetime]::Now)
    try { $response=$simulator.Simulate($req) } catch { $_.Exception.InnerException.ToString(); throw }
    $script:outcome=@{}
    foreach ($v in $response.Variables) {
        if ($v.FunctionBlockId -ne 1) {
            $script:vars[$script:timerBase[$v.FunctionBlockId]+$v.VariableIndex]=$v
            continue
        }
        $script:vars[$v.VariableIndex]=$v
        $name=$names[$v.VariableIndex]
        $script:outcome[$name]=if($v.Value.Length -eq 1){[int]$v.Value[0]}else{[bitconverter]::ToUInt32($v.Value,0)}
    }
}
function Assert-Scan ($expected){
    foreach($key in $expected.Keys){
        if($script:outcome[$key] -ne $expected[$key]){throw "Cycle $script:cycle, $key expected $($expected[$key]), got $($script:outcome[$key])"}
        $script:checks++
    }
}

# The runtime advances time in whole milliseconds. TP can stay active
# through the scan exactly at T, then goes low on the next scan.
foreach ($duration in @(0,1,4,5,10,19,65535)) {
    Reset-Tracking
    $expected=if ($duration -eq 0) {10} else {[Math]::Max(5,$duration)}
    Invoke-Scan 0
    Invoke-Scan 1 1 -width $duration
    Assert-Scan @{photo_signal=1;capture_photos=1;photo_objects_count=1;photo_width=$expected}
    # A live update must not shorten or extend this pulse.
    Invoke-Scan 2 -width 7 -step ($expected-1)
    Assert-Scan @{photo_signal=1;capture_photos=1;photo_width=$expected}
    Invoke-Scan 3 -width 7 -step 2
    Assert-Scan @{photo_signal=0;photo_busy=1;capture_photos=1}
    Invoke-Scan 4 -step 4
    Assert-Scan @{photo_signal=0;photo_busy=1}
    Invoke-Scan 5 -step 2
    Assert-Scan @{photo_signal=0;photo_busy=0}
    Invoke-Scan 6 1 -width 7
    Assert-Scan @{photo_signal=1;photo_width=7;capture_photos=2}
}

# A missed window cannot consume an ID. A cap still in its window may wait.
Reset-Tracking
Invoke-Scan 0 1
Invoke-Scan 1
Invoke-Scan 2 1
Invoke-Scan 3
Assert-Scan @{photo_signal=1;photo_request=0;capture_photos=1;photo_missed_count=1}
Invoke-Scan 4 1 -photo 10 -tol 5
Invoke-Scan 9 -step 8
Assert-Scan @{photo_signal=0;photo_busy=1;capture_photos=1;queue_count=1}
Invoke-Scan 11 -step 6
Invoke-Scan 12
Assert-Scan @{photo_signal=1;capture_photos=2;photo_missed_count=1;queue_count=0}

# An abort or test lock must not reassert an old pulse after restart.
foreach ($test in @(0,1)) {
    Reset-Tracking
    Invoke-Scan 0 1
    Invoke-Scan 1 -capture $test -testMode $test
    Assert-Scan @{photo_signal=0;capture_photos=0}
    Invoke-Scan 2 -capture 0
    Invoke-Scan 3
    Assert-Scan @{photo_signal=0;photo_busy=1;capture_photos=0}
    Invoke-Scan 4 -step 12
    Invoke-Scan 5 -step 8
    Invoke-Scan 6 1
    Assert-Scan @{photo_signal=1;photo_objects_count=2;capture_photos=1}
}

# During handshake the existing pulse finishes. No new pulse can start.
Reset-Tracking
Invoke-Scan 0 1
Invoke-Scan 1 -capture 2
Assert-Scan @{photo_signal=1;start_phase=0}
Invoke-Scan 2 -capture 2 -step 11
Assert-Scan @{photo_signal=0;start_phase=0}
Invoke-Scan 3 -capture 2 -step 6
Invoke-Scan 4 -capture 2
Assert-Scan @{photo_signal=0;start_phase=202;capture_photos=1}
Invoke-Scan 5 -capture 2 -analysis 1
Assert-Scan @{start_phase=203}
Invoke-Scan 6 1 -analysis 1 -width 12
Assert-Scan @{photo_signal=1;start_phase=204;capture_photos=2;waiting_quality=1}
Invoke-Scan 7 -analysis 1 -quality 32778
Assert-Scan @{count_bad_signals=1;waiting_quality=0;photo_signal=1;sync_fault=0}
Invoke-Scan 8 -analysis 1 -step 14
Invoke-Scan 9 -analysis 1 -step 8
Invoke-Scan 12 1 -analysis 1
Invoke-Scan 14 -analysis 1 -quality 32781
Assert-Scan @{photo_signal=1;capture_photos=3;count_good_signals=1;count_bad_signals=1;queue_count=2}
Invoke-Scan 36 -analysis 1 -step 18
Assert-Scan @{drop_signal=1;dropped_objects_count=1;queue_count=1}
Invoke-Scan 42 -analysis 1 -step 7
Assert-Scan @{drop_signal=0;dropped_objects_count=1;queue_count=0;sync_fault=0;no_quality_count=0}

# Cover a full 13-bit rollover with a short run near the boundary.
Reset-Tracking
Invoke-Scan 0 -capture 2
Invoke-Scan 0 -capture 2 -analysis 1
[BitConverter]::GetBytes([uint32]8190).CopyTo($script:vars[[array]::IndexOf($names,'capture_photos')].Value,0)
Invoke-Scan 10 1 -analysis 1
Assert-Scan @{capture_photos=8191;photo_signal=1;waiting_quality=1}
Invoke-Scan 20 -analysis 1 -quality 65533 -step 14
Invoke-Scan 25 -analysis 1 -step 12
Invoke-Scan 30 1 -analysis 1
Assert-Scan @{capture_photos=8192;photo_signal=1;waiting_quality=1}
Invoke-Scan 40 -analysis 1 -quality 32770 -step 15
Assert-Scan @{count_good_signals=1;count_bad_signals=1;sync_fault=0;drop_signal=0}
Invoke-Scan 60 -analysis 1 -step 15
Assert-Scan @{drop_signal=1;dropped_objects_count=1;queue_count=0;sync_fault=0}

# Exercise different scan intervals at a nominal 75 ms product spacing.
foreach($tick in @(1,2,3,5,7)) {
    Reset-Tracking
    $interval=[int][Math]::Ceiling(75.0/$tick)
    $prev=0
    $rises=0
    $lowAt=0
    for ($i=0; $i -lt (4*$interval); $i++) {
        Invoke-Scan $i -edge ([int](($i % $interval) -eq 0)) -step $tick
        if ($prev -ne $outcome.photo_signal) {
            if ($outcome.photo_signal) {
                if ($rises -gt 0 -and $cycle - $lowAt -lt 5) {throw "Insufficient off interval at $tick ms"}
                $rises++
                $highAt=$cycle
            } else {
                $lowAt=$cycle
                if ($lowAt-$highAt -lt 10 -or $lowAt-$highAt -gt (10+$tick)) {throw "Pulse width mismatch at $tick ms"}
            }
            $script:checks++
        }
        $prev=$outcome.photo_signal
    }
    Assert-Scan @{capture_photos=4;photo_objects_count=4;photo_missed_count=0;photo_signal=0}
    if ($rises -ne 4) {throw "Unexpected pulse count at $tick ms"}
}
# Issue real K7 pulses with sufficient low time, leaving the caps pending.
function Start-PhotoSeries([uint32]$baseline,[int]$count,[int]$distance=100) {
    Reset-Tracking
    Invoke-Scan 0 -capture 2
    Invoke-Scan 0 -capture 2 -analysis 1
    [BitConverter]::GetBytes($baseline).CopyTo($script:vars[[array]::IndexOf($names,'capture_photos')].Value,0)
    for ($k=1; $k -le $count; $k++) {
        $at=10*$k
        Invoke-Scan $at 1 -analysis 1 -eject $distance -step 10
        Invoke-Scan ($at+1) -analysis 1 -eject $distance -step 14
        Invoke-Scan ($at+2) -analysis 1 -eject $distance -step 8
    }
    Assert-Scan @{capture_photos=(([long]$baseline+$count) % 4294967296);waiting_quality=$count;queue_count=$count;start_phase=204;sync_fault=0}
}

# Missing result for 9 (unrelated to the camera gap), absent frames 10,11,
# NG at 12 and OK at 13. Only the fourth product may cause an ejection.
Start-PhotoSeries 8 5
Invoke-Scan 53 -analysis 1 -eject 100 -quality 4146
Assert-Scan @{waiting_quality=2;count_bad_signals=1;count_good_signals=0;sync_fault=0;ignored_signals=0}
Invoke-Scan 54 -analysis 1 -eject 100 -quality 4146
Assert-Scan @{waiting_quality=2;ignored_signals=1;count_bad_signals=1;sync_fault=0}
Invoke-Scan 55 -analysis 1 -eject 100 -quality 32821
Assert-Scan @{waiting_quality=1;count_good_signals=1;count_bad_signals=1;count_all_signals=3}
foreach($at in @(110,120,130,140,150)) {
    Invoke-Scan $at -analysis 1 -eject 100
    Assert-Scan @{no_quality_count=1;drop_signal=[int]($at -eq 140);dropped_objects_count=[int]($at -ge 140);sync_fault=0}
}
Assert-Scan @{queue_count=0;drop_missed_count=0}

# An accepted prior verdict stays intact. The combined word addresses the
# fourth product across short ID, normal ID, Modbus and UDINT rollover.
foreach ($basePhoto in @(509,8190,65533,4294967293)) {
    foreach ($code in @(1,2,3)) {
        Start-PhotoSeries $basePhoto 5
        $first=32768+(($basePhoto+1)%8192)*4+2
        $word=4096+(($basePhoto+4)%512)*4+$code
        Invoke-Scan 53 -analysis 1 -quality $first
        Invoke-Scan 54 -analysis 1 -quality $word
        Assert-Scan @{waiting_quality=1;count_good_signals=[int]($code -eq 1);count_bad_signals=(1+[int]($code -eq 2));sync_fault=0}
        foreach($at in @(110,120,130,140)) {
            Invoke-Scan $at -analysis 1
            Assert-Scan @{drop_signal=[int](($at -eq 110) -or ($at -eq 140 -and $code -eq 2));no_quality_count=0;sync_fault=0}
        }
        Invoke-Scan 141 -analysis 1 -quality $word
        Assert-Scan @{waiting_quality=1;ignored_signals=1;drop_signal=0;queue_count=1}
    }
}

# Maximum encodable gap and full circular queue, first_idx == next free index.
Start-PhotoSeries 0 16 500
Invoke-Scan 163 -analysis 1 -eject 500 -quality 30786
Assert-Scan @{waiting_quality=0;count_bad_signals=1;count_good_signals=0;queue_count=16;sync_fault=0}
Invoke-Scan 659 -analysis 1 -eject 500
Assert-Scan @{queue_count=1;dropped_objects_count=0;no_quality_count=0;sync_fault=0}
Invoke-Scan 660 -analysis 1 -eject 500
Assert-Scan @{queue_count=0;drop_signal=1;dropped_objects_count=1;sync_fault=0}

# Outside this analysis, future target, malformed code, untagged value.
foreach ($bad in @(@(4142,1),@(4154,1),@(4144,4),@(3,4))) {
    Start-PhotoSeries 10 3
    Invoke-Scan 33 -analysis 1 -quality $bad[0]
    Assert-Scan @{waiting_quality=3;sync_fault=1;fault_reason=$bad[1];count_bad_signals=0;drop_signal=0}
}
"PASS: $checks checks in the OWEN ST simulator."

