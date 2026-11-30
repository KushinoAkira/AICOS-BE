[CmdletBinding()]
param([switch]$Run, [switch]$Check)
$ErrorActionPreference='Stop'
$repository=Split-Path $PSScriptRoot -Parent
if($Run -and $Check){throw 'Choose read-only -Check or approved -Run, not both.'}
if(-not $Run -and -not $Check){Write-Output 'Plan: one restricted proxy + hidden cloudflared Quick Tunnel; no credentials/provider setup/feature activation/payment. Use -Check for preflight; -Run requires explicit public-ingress approval.';return}
$image='nginx@sha256:caf4e1e032a20f9c3c5e28fc7f25ffd768ad8677b4975c54193075997b3a97e3'
$network='aicos-main_default'
$exe=Join-Path $env:LOCALAPPDATA 'AICOS/tools/cloudflared/2026.11.1/cloudflared.exe'
$expected='341deda3db5ec498a0482254d6c38c0b7cf01a30c37bb5dd95d2216d08955e35'
if(-not(Test-Path -LiteralPath $exe) -or (Get-FileHash -LiteralPath $exe -Algorithm SHA256).Hash -ine $expected){throw 'Verified cloudflared binary required.'}
$runtime=Join-Path $env:LOCALAPPDATA 'AICOS/payos-staff'
$statePath=Join-Path $runtime 'tunnel-session.json'
if(Test-Path -LiteralPath $statePath){throw 'An existing tunnel record requires review; not replacing it.'}
if(Get-NetTCPConnection -LocalPort 18081 -State Listen -ErrorAction SilentlyContinue){throw 'Proxy port already occupied.'}
if(@('config.yml','config.yaml')|Where-Object{Test-Path -LiteralPath (Join-Path $env:USERPROFILE ('.cloudflared/'+$_))}){throw 'Existing cloudflared configuration requires review.'}
function Invoke-TunnelDocker([string[]]$Arguments){
    $output=& docker @Arguments
    if($LASTEXITCODE -ne 0){throw ('Docker failed: '+$Arguments[0])}
    return $output
}
function Snapshot {
    $ids=@(Invoke-TunnelDocker -Arguments @('ps','-aq'))
    if(-not $ids.Count){return @()}
    $items=Invoke-TunnelDocker -Arguments (@('inspect')+$ids)|ConvertFrom-Json
    return @($items|ForEach-Object{[pscustomobject]@{Id=$_.Id;Image=$_.Image;Started=$_.State.StartedAt;Status=$_.State.Status}})
}
# Guard against the running Payments container itself (not a hard-coded id/image, which goes stale after every rollout):
# it must be running with migrations OFF and staff payOS creation OFF. Its identity is recorded in the result for the operator to compare.
$payment=@(Invoke-TunnelDocker -Arguments @('inspect','aicos-main-payment')|ConvertFrom-Json)[0]
if(-not $payment.State.Running -or $payment.Config.Labels.'com.docker.compose.project' -ne 'aicos-main'){throw 'Payments container is not the running aicos-main service.'}
if($payment.Config.Env -notcontains 'Database__MigrateOnStartup=false'){throw 'Migrations must stay off on the running Payments container.'}
$paymentIdentity=$payment.Id.Substring(0,12)+' / '+$payment.Image.Substring(0,19)
$gateway=@(Invoke-TunnelDocker -Arguments @('inspect','aicos-main-gateway')|ConvertFrom-Json)[0]
if($gateway.NetworkSettings.Networks.$network.Aliases -notcontains 'gateway'){throw 'Gateway network alias mismatch.'}
if(@(Invoke-TunnelDocker -Arguments @('ps','-aq','--filter','label=com.docker.compose.project=aicos-payos-webhook-test')).Count){throw 'Standalone proxy project already exists; review before reuse.'}
$before=@(Snapshot)
Add-Type -AssemblyName System.Net.Http
$handler=New-Object Net.Http.HttpClientHandler
$handler.AllowAutoRedirect=$false
$client=New-Object Net.Http.HttpClient($handler)
$client.Timeout=[TimeSpan]::FromSeconds(5)
function Get-Response([string]$url){return $client.GetAsync($url).GetAwaiter().GetResult()}
$client.DefaultRequestHeaders.Add('X-Aicos-Return-Read-Only','1')
$probe=Get-Response 'http://127.0.0.1:8081/api/v1/payments/payos/return'
try{if([int]$probe.StatusCode -ne 302 -or @($probe.Headers.GetValues('X-Aicos-Return-Mode'))[0] -ne 'read-only'){throw 'Readonly capability missing.'}}finally{$probe.Dispose()}
if($Check){$client.Dispose();$handler.Dispose();Write-Output ('PASS read-only preflight: Payments '+$paymentIdentity+' running with migrations OFF, Gateway alias, proxy port, verified cloudflared, return capability; existing containers: '+$before.Count+'. No public ingress or configuration change.');return}
$null=New-Item -ItemType Directory -Path $runtime -Force
$priorImage=$env:AICOS_PAYOS_PROXY_IMAGE;$priorNetwork=$env:AICOS_PAYOS_GATEWAY_NETWORK
$proxyId=$null;$tunnelProcess=$null;$success=$false
Push-Location $repository
try {
    $env:AICOS_PAYOS_PROXY_IMAGE=$image;$env:AICOS_PAYOS_GATEWAY_NETWORK=$network
    $null=Invoke-TunnelDocker -Arguments @('compose','--env-file','NUL','-f','compose.payos-webhook.yml','config','--quiet')
    $null=Invoke-TunnelDocker -Arguments @('compose','--env-file','NUL','-f','compose.payos-webhook.yml','up','-d','--no-deps','webhook-proxy')
    $proxyId=Invoke-TunnelDocker -Arguments @('compose','--env-file','NUL','-f','compose.payos-webhook.yml','ps','-q','webhook-proxy')
    $proxy=@(Invoke-TunnelDocker -Arguments @('inspect',$proxyId)|ConvertFrom-Json)[0]
    $binding=@($proxy.HostConfig.PortBindings.'8080/tcp')
    if($proxy.Config.User -ne '101:101' -or -not $proxy.HostConfig.ReadonlyRootfs -or $binding.Count -ne 1 -or
       $binding[0].HostIp -ne '127.0.0.1' -or $binding[0].HostPort -ne '18081' -or
       @($proxy.NetworkSettings.Networks.PSObject.Properties.Name).Count -ne 1 -or
       $proxy.NetworkSettings.Networks.PSObject.Properties.Name -ne $network){throw 'Proxy isolation mismatch.'}
    $checks=@{'/payos/result'=200;'/api/v1/payments/payos/webhook'=405;'/api/v1/identity/auth/login'=404;'/api/v1/payments/bills'=404}
    foreach($entry in $checks.GetEnumerator()){
        $response=Get-Response ('http://127.0.0.1:18081'+$entry.Key)
        try{if([int]$response.StatusCode -ne $entry.Value){throw 'Local allowlist failed.'}}finally{$response.Dispose()}
    }
    $stamp=[DateTime]::UtcNow.ToString('yyyyMMddTHHmmss')
    $stdout=Join-Path $runtime ($stamp+'-cloudflared.stdout.log')
    $stderr=Join-Path $runtime ($stamp+'-cloudflared.stderr.log')
    $tunnelProcess=Start-Process -FilePath $exe -ArgumentList @('tunnel','--no-autoupdate','--url','http://127.0.0.1:18081','--protocol','http2','--metrics','127.0.0.1:0') -WindowStyle Hidden -PassThru -RedirectStandardOutput $stdout -RedirectStandardError $stderr
    $base=$null
    for($probeIndex=0;$probeIndex -lt 40;$probeIndex++){
        $tunnelProcess.Refresh()
        if($tunnelProcess.HasExited){throw 'Cloudflared stopped before readiness.'}
        $logs=Get-Content -LiteralPath $stderr -Raw -ErrorAction SilentlyContinue
        if($logs -match 'https://[a-z0-9-]+\.trycloudflare\.com'){$base=$Matches[0];try{$response=Get-Response ($base+'/payos/result');try{if([int]$response.StatusCode -eq 200){break}}finally{$response.Dispose()}}catch{}}
        $base=$null
        Start-Sleep -Milliseconds 500
    }
    if(-not $base){throw 'Public HTTPS not ready.'}
    foreach($entry in $checks.GetEnumerator()){
        $response=Get-Response ($base+$entry.Key)
        try{if([int]$response.StatusCode -ne $entry.Value){throw 'Public allowlist failed.'}}finally{$response.Dispose()}
    }
    $response=Get-Response ($base+'/api/v1/payments/payos/return')
    try{if([int]$response.StatusCode -ne 302 -or @($response.Headers.GetValues('X-Aicos-Return-Mode'))[0] -ne 'read-only'){throw 'Public return capability failed.'}}finally{$response.Dispose()}
    $after=@(Snapshot)
    foreach($original in $before){$current=@($after|Where-Object Id -eq $original.Id);if($current.Count -ne 1 -or ($current[0]|ConvertTo-Json -Compress) -cne ($original|ConvertTo-Json -Compress)){throw 'Existing container changed.'}}
    $state=[ordered]@{StartedUtc=[DateTime]::UtcNow.ToString('o');PublicBaseUrl=$base;WebhookUrl=$base+'/api/v1/payments/payos/webhook';ReturnUrl=$base+'/api/v1/payments/payos/return';ResultUrl=$base+'/payos/result';ProcessId=$tunnelProcess.Id;ProcessStartUtc=$tunnelProcess.StartTime.ToUniversalTime().ToString('o');ProxyContainerId=$proxyId;ExistingContainersUnchanged=$before.Count;CreationEnabled=$false;RuntimeUrlsConfigured=$false;Branch='Nguyen Hue Q1';CloudflaredSha256=$expected}
    $state|ConvertTo-Json|Set-Content -LiteralPath $statePath -Encoding UTF8
    $success=$true
    Write-Output ('PASS restricted public HTTPS: '+$base)
    Write-Output ('Tunnel PID '+$tunnelProcess.Id+'; existing containers unchanged: '+$before.Count+'; payOS creation OFF. Runtime return/result URLs still need configuration.')
} finally {
    $env:AICOS_PAYOS_PROXY_IMAGE=$priorImage;$env:AICOS_PAYOS_GATEWAY_NETWORK=$priorNetwork
    if(-not $success){
        if($tunnelProcess -and -not $tunnelProcess.HasExited){$tunnelProcess.Kill()}
        if($proxyId){$actual=@(Invoke-TunnelDocker -Arguments @('inspect',$proxyId)|ConvertFrom-Json)[0];if($actual.Id -eq $proxyId -and $actual.Config.Labels.'com.docker.compose.project' -eq 'aicos-payos-webhook-test'){$null=Invoke-TunnelDocker -Arguments @('rm','-f',$proxyId)}}
    }
    $client.Dispose();$handler.Dispose();Pop-Location
}
