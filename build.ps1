param(
    [string]$GamePath = 'C:\Program Files (x86)\Steam\steamapps\common\Nuclear Option',
    [string]$CompilerPath = (Join-Path $PSScriptRoot 'compiler\tasks\net472\csc.exe'),
    [string]$BlueprinterPath = (Join-Path $PSScriptRoot 'Blueprinter_2.2.1.dll')
)
$ErrorActionPreference='Stop'
$managed=Join-Path $GamePath 'NuclearOption_Data\Managed'
$build=Join-Path $PSScriptRoot 'build'
New-Item -ItemType Directory -Path $build -Force | Out-Null
$argsList=@('/nostdlib+','/target:library','/langversion:latest','/optimize+','/deterministic+',('/out:"'+(Join-Path $build 'A19J.dll')+'"'))
foreach($name in @('mscorlib.dll','netstandard.dll','System.dll','System.Core.dll','Assembly-CSharp.dll','UnityEngine.dll','UnityEngine.CoreModule.dll','UnityEngine.PhysicsModule.dll','UnityEngine.ParticleSystemModule.dll','UnityEngine.AudioModule.dll','Mirage.dll','Mirage.SocketLayer.dll','Mirage.Sockets.Udp.dll','UniTask.dll','UnityEngine.AssetBundleModule.dll','UnityEngine.UnityWebRequestModule.dll')) {
    $argsList += '/reference:"'+(Join-Path $managed $name)+'"'
}
foreach($name in @('BepInEx.dll','0Harmony.dll')) { $argsList += '/reference:"'+(Join-Path $GamePath ('BepInEx\core\'+$name))+'"' }
$argsList += '/reference:"'+$BlueprinterPath+'"'
$argsList += '"'+(Join-Path $PSScriptRoot 'A19JPlugin.cs')+'"'
$argsList += '"'+(Join-Path $PSScriptRoot 'A19JNetworking.cs')+'"'
$argsList += '"'+(Join-Path $PSScriptRoot 'A19JMultiplayerValidation.cs')+'"'
$response=Join-Path $build 'compile.rsp'
$argsList | Set-Content -LiteralPath $response
& $CompilerPath ('@'+$response)
if($LASTEXITCODE -ne 0) {throw 'A19J compilation failed.'}
Get-FileHash -LiteralPath (Join-Path $build 'A19J.dll') -Algorithm SHA256


