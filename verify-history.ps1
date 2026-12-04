param([string]$GamePath = "${env:ProgramFiles(x86)}\Steam\steamapps\common\Cities Skylines II")

$ErrorActionPreference = 'Stop'
$managed = Join-Path $GamePath 'Cities2_Data/Managed'
foreach ($assembly in 'Unity.Collections','Unity.Entities','Unity.Mathematics','UnityEngine.CoreModule','Colossal.Core','Game') {
    $null = [Reflection.Assembly]::LoadFrom((Join-Path $managed "$assembly.dll"))
}
$dll = [Reflection.Assembly]::LoadFrom((Join-Path $PSScriptRoot 'dist/CivicServiceTraffic/CivicServiceTraffic.dll'))
$type = $dll.GetType('CivicServiceTraffic.RequestHistorySystem', $true)
$history = [Activator]::CreateInstance($type)
$observe = $type.GetMethod('Observe', [Reflection.BindingFlags]'NonPublic,Instance')
$request = [Unity.Entities.Entity]::new()
$request.Index = 42
$request.Version = 1

function Record([uint32]$frame, [byte]$count, [bool]$failed) {
    $observe.Invoke($history, [object[]]@($request, $frame, $count, $failed))
}
function Check-Record([uint32]$start, $counterFailure, $pathFailure) {
    $value = [CivicServiceTraffic.RequestHistorySystem+Observation]::new()
    if (!$history.TryGet($request,[ref]$value)) { throw 'Active request is missing' }
    if ($value.FirstSeen -ne $start -or $value.HasTimedFailure -ne ($null -ne $counterFailure) -or
        $value.HasPathFailure -ne ($null -ne $pathFailure)) { throw 'Incorrect observation flags or age' }
    if (($value.HasTimedFailure -and $value.LastFailure -ne $counterFailure) -or
        ($value.HasPathFailure -and $value.LastPathFailure -ne $pathFailure)) { throw 'Incorrect failure timestamp' }
}
Record 0 3 $false
Check-Record 0 $null $null
Record 64 4 $false
Check-Record 0 64 $null
Record 128 0 $true
Record 192 0 $true
Check-Record 0 64 128
Record 256 1 $false
Record 320 1 $true
Check-Record 0 256 320

Add-Type @'
using System;
using System.Collections.Generic;
using System.Reflection;
public class CivicHistoryStream : DispatchProxy {
    public readonly Queue<object> Tokens = new Queue<object>();
    protected override object Invoke(MethodInfo method, object[] args) {
        if (method.Name == "Write") Tokens.Enqueue(args[0]);
        else if (method.Name == "Read") args[0] = Tokens.Dequeue();
        else throw new NotSupportedException(method.Name);
        return null;
    }
}
'@
$writerType = [Colossal.Serialization.Entities.IWriter]
$readerType = [Colossal.Serialization.Entities.IReader]
$writer = [Reflection.DispatchProxy]::Create($writerType,[CivicHistoryStream])
$type.GetMethod('Serialize').MakeGenericMethod($writerType).Invoke($history,@($writer))
$reader = [Reflection.DispatchProxy]::Create($readerType,[CivicHistoryStream])
foreach ($token in $writer.Tokens) { $reader.Tokens.Enqueue($token) }
$history = [Activator]::CreateInstance($type)
$type.GetMethod('Deserialize').MakeGenericMethod($readerType).Invoke($history,@($reader))
if ($reader.Tokens.Count) { throw 'Unread request history' }
Record 384 1 $true
Check-Record 0 256 320
$request.Version = 2
$value = [CivicServiceTraffic.RequestHistorySystem+Observation]::new()
if ($history.TryGet($request,[ref]$value)) { throw 'Reused entity inherited an older request' }
Record 400 1 $true
Check-Record 400 $null 400
$type.GetMethod('SetDefaults').Invoke($history, [object[]]@(,$null))
if ($history.TryGet($request,[ref]$value)) { throw 'History leaked into the next city' }
Write-Output 'Passed initial observation, distinct dispatch/path failure timestamps, repeat, reset, entity reuse, save recovery and city isolation.'
