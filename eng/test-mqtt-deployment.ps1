# Copyright (c) 2026 xregistry-dotnet contributors.
# SPDX-License-Identifier: MIT

[CmdletBinding(DefaultParameterSetName = 'Fixture')]
param(
    [string] $Image = 'docker.io/library/eclipse-mosquitto:2.1.2-alpine',
    [string] $ScratchRoot = [IO.Path]::GetTempPath(),
    [ValidateSet('podman', 'docker')]
    [string] $ContainerRuntime = 'podman',
    [ValidateScript({ [IO.Path]::IsPathFullyQualified($_) -and (Test-Path -LiteralPath $_ -PathType Container) })]
    [string] $BrokerDirectory,
    [switch] $PodmanWslLoopback,
    [Parameter(Mandatory, ParameterSetName = 'Command')]
    [ValidateNotNullOrEmpty()]
    [string] $FixtureCommand,
    [Parameter(ParameterSetName = 'Command')]
    [string[]] $FixtureArguments = @(),
    [Parameter(ParameterSetName = 'Fixture')]
    [ValidateScript({ [IO.Path]::IsPathFullyQualified($_) -and (Test-Path -LiteralPath $_ -PathType Leaf) })]
    [string] $NativeTestHost,
    [Parameter(Mandatory, ParameterSetName = 'NativeSuite')]
    [ValidateSet('net8.0', 'net10.0', 'net11.0')]
    [string] $Framework,
    [Parameter(Mandatory, ParameterSetName = 'NativeSuite')]
    [ValidateSet('win-x64', 'win-arm64', 'linux-x64', 'linux-arm64')]
    [string] $RuntimeIdentifier,
    [Parameter(Mandatory, ParameterSetName = 'NativeSuite')]
    [ValidateScript({ [IO.Path]::IsPathFullyQualified($_) -and (Test-Path -LiteralPath $_ -PathType Container) })]
    [string] $ArtifactsRoot
)

$ErrorActionPreference = 'Stop'
$root = Split-Path -Parent $PSScriptRoot
$fullNativeSuite = $PSCmdlet.ParameterSetName -eq 'NativeSuite'
if ($PodmanWslLoopback -and ($ContainerRuntime -ne 'podman' -or $BrokerDirectory)) {
    throw 'PodmanWslLoopback requires the Podman container runtime.'
}
if ($BrokerDirectory) {
    if (!$IsWindows) { throw 'BrokerDirectory requires the portable Windows Mosquitto binaries.' }
    $brokerExecutable = Join-Path $BrokerDirectory 'mosquitto.exe'
    $passwordExecutable = Join-Path $BrokerDirectory 'mosquitto_passwd.exe'
    foreach ($executable in @($brokerExecutable, $passwordExecutable)) {
        if (!(Test-Path -LiteralPath $executable -PathType Leaf)) { throw "Missing broker fixture executable: $executable." }
    }
}
elseif (!(Get-Command $ContainerRuntime -CommandType Application -ErrorAction SilentlyContinue)) {
    throw "The MQTT fixture requires $ContainerRuntime on PATH."
}
if ($PSCmdlet.ParameterSetName -eq 'Command') {
    $FixtureCommand = (Get-Command $FixtureCommand -CommandType Application | Select-Object -First 1).Source
}
if ($fullNativeSuite) {
    if (!$env:XREGISTRY_TEST_MQTT_PAHO -or !(Test-Path -LiteralPath $env:XREGISTRY_TEST_MQTT_PAHO -PathType Container)) {
        throw 'Set XREGISTRY_TEST_MQTT_PAHO to the installed Paho package directory for the complete Federation suite.'
    }
    if (!$env:XREGISTRY_TEST_OPENUSD_PYTHON -or
        !(Test-Path -LiteralPath $env:XREGISTRY_TEST_OPENUSD_PYTHON -PathType Leaf)) {
        throw 'Set XREGISTRY_TEST_OPENUSD_PYTHON to the Python executable with OpenUSD installed for the complete Federation suite.'
    }
}
$name = 'xreg-mqtt-' + [Guid]::NewGuid().ToString('N')
$fixture = [IO.Directory]::CreateDirectory((Join-Path $ScratchRoot $name)).FullName
$created = $false
$brokerProcess = $null
$certificate = $null
$originalEnvironment = @{}
foreach ($key in @('XREGISTRY_TEST_MQTT_BROKER', 'XREGISTRY_TEST_MQTT_CA',
        'XREGISTRY_TEST_MQTT_SENDER_PASSWORD', 'XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD')) {
    $originalEnvironment[$key] = [Environment]::GetEnvironmentVariable($key)
}

try {
    $rsa = [Security.Cryptography.RSA]::Create(2048)
    try {
        $request = [Security.Cryptography.X509Certificates.CertificateRequest]::new(
            'CN=localhost', $rsa, [Security.Cryptography.HashAlgorithmName]::SHA256,
            [Security.Cryptography.RSASignaturePadding]::Pkcs1)
        $san = [Security.Cryptography.X509Certificates.SubjectAlternativeNameBuilder]::new()
        $san.AddDnsName('localhost')
        $request.CertificateExtensions.Add($san.Build())
        $request.CertificateExtensions.Add([Security.Cryptography.X509Certificates.X509BasicConstraintsExtension]::new($true, $false, 0, $true))
        $certificate = $request.CreateSelfSigned([DateTimeOffset]::UtcNow.AddMinutes(-2), [DateTimeOffset]::UtcNow.AddHours(1))
        [IO.File]::WriteAllText((Join-Path $fixture 'ca.pem'), $certificate.ExportCertificatePem())
        [IO.File]::WriteAllText((Join-Path $fixture 'key.pem'), $rsa.ExportPkcs8PrivateKeyPem())
    }
    finally { $rsa.Dispose() }

    $network = @('-p', '127.0.0.1::8883')
    if ($BrokerDirectory) {
        $local = [Net.Sockets.TcpListener]::new([Net.IPAddress]::Loopback, 0)
        $local.Start()
        try { $port = $local.LocalEndpoint.Port }
        finally { $local.Stop() }
        $listener = "listener $port 127.0.0.1"
    }
    elseif ($PodmanWslLoopback) {
        $portText = podman machine ssh -- python3 -c '"import socket; s=socket.socket(); s.bind((socket.inet_ntoa(bytes([127,0,0,1])),0)); print(s.getsockname()[1])"'
        if ($LASTEXITCODE -ne 0 -or $portText -notmatch '^\d+$') { throw 'Could not select a private WSL loopback port.' }
        $port = [int]$portText
        $listener = "listener $port 127.0.0.1"
        $network = @('--network', 'host')
    }
    else {
        $listener = 'listener 8883 0.0.0.0'
    }
    $brokerPath = if ($BrokerDirectory) { $fixture } else { '/mosquitto/config' }
    @"
$listener
allow_anonymous false
certfile $brokerPath/ca.pem
keyfile $brokerPath/key.pem
password_file $brokerPath/passwords
acl_file $brokerPath/acl
retain_available false
persistence false
"@ | Set-Content -LiteralPath (Join-Path $fixture 'mosquitto.conf') -Encoding ascii
    @'
user xregsender
topic write qualification/deployment/request/#
topic read qualification/deployment/reply
topic read qualification/events
user xregreceiver
topic read qualification/deployment/request/#
topic write qualification/deployment/reply
topic write qualification/events
'@ | Set-Content -LiteralPath (Join-Path $fixture 'acl') -Encoding ascii

    $env:XREGISTRY_TEST_MQTT_SENDER_PASSWORD = [Guid]::NewGuid().ToString('N')
    $env:XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD = [Guid]::NewGuid().ToString('N')
    $env:XREGISTRY_TEST_MQTT_CA = Join-Path $fixture 'ca.pem'
    $brokerCommand = @'
mosquitto_passwd -b -c /mosquitto/config/passwords xregsender "$XREGISTRY_TEST_MQTT_SENDER_PASSWORD" &&
mosquitto_passwd -b /mosquitto/config/passwords xregreceiver "$XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD" &&
chown mosquitto /mosquitto/config/key.pem /mosquitto/config/passwords /mosquitto/config/acl &&
chmod 600 /mosquitto/config/key.pem /mosquitto/config/passwords /mosquitto/config/acl &&
exec mosquitto -c /mosquitto/config/mosquitto.conf
'@
    if ($BrokerDirectory) {
        $passwordFile = Join-Path $fixture 'passwords'
        & $passwordExecutable -b -c $passwordFile xregsender $env:XREGISTRY_TEST_MQTT_SENDER_PASSWORD
        if ($LASTEXITCODE -ne 0) { throw 'Broker sender password setup failed.' }
        & $passwordExecutable -b $passwordFile xregreceiver $env:XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD
        if ($LASTEXITCODE -ne 0) { throw 'Broker receiver password setup failed.' }
        $start = [Diagnostics.ProcessStartInfo]::new($brokerExecutable)
        $start.UseShellExecute = $false
        $start.CreateNoWindow = $true
        $start.ArgumentList.Add('-c')
        $start.ArgumentList.Add((Join-Path $fixture 'mosquitto.conf'))
        $brokerProcess = [Diagnostics.Process]::Start($start)
    }
    else {
        & $ContainerRuntime create --pull=never --name $name --user 0 @network `
            --env XREGISTRY_TEST_MQTT_SENDER_PASSWORD --env XREGISTRY_TEST_MQTT_RECEIVER_PASSWORD `
            --entrypoint /bin/sh $Image -c ($brokerCommand -replace "`r", '') | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Broker container creation failed.' }
        $created = $true
        foreach ($file in @('ca.pem', 'key.pem', 'mosquitto.conf', 'acl')) {
            & $ContainerRuntime cp (Join-Path $fixture $file) "${name}:/mosquitto/config/$file"
            if ($LASTEXITCODE -ne 0) { throw "Broker fixture copy failed for $file." }
        }
        & $ContainerRuntime start $name | Out-Null
        if ($LASTEXITCODE -ne 0) { throw 'Broker startup failed.' }
        if (!$PodmanWslLoopback) {
            $published = & $ContainerRuntime port $name 8883/tcp
            if ($LASTEXITCODE -ne 0 -or $published -notmatch '^127\.0\.0\.1:(\d+)$') { throw 'No loopback broker port.' }
            $port = [int]$Matches[1]
        }
    }
    $tlsOptions = [Net.Security.SslClientAuthenticationOptions]::new()
    $tlsOptions.TargetHost = 'localhost'
    $tlsOptions.CertificateChainPolicy = [Security.Cryptography.X509Certificates.X509ChainPolicy]::new()
    $tlsOptions.CertificateChainPolicy.TrustMode = [Security.Cryptography.X509Certificates.X509ChainTrustMode]::CustomRootTrust
    $tlsOptions.CertificateChainPolicy.CustomTrustStore.Add($certificate) | Out-Null
    $tlsOptions.CertificateChainPolicy.DisableCertificateDownloads = $true
    $tlsOptions.CertificateChainPolicy.RevocationMode = [Security.Cryptography.X509Certificates.X509RevocationMode]::NoCheck
    $deadline = [Threading.CancellationTokenSource]::new([TimeSpan]::FromSeconds(10))
    try {
        while ($true) {
            if ($brokerProcess -and $brokerProcess.HasExited) { throw 'The Windows broker exited before TLS readiness.' }
            $probe = [Net.Sockets.TcpClient]::new()
            try {
                $probe.ConnectAsync('127.0.0.1', $port, $deadline.Token).AsTask().GetAwaiter().GetResult() | Out-Null
                $tls = [Net.Security.SslStream]::new($probe.GetStream())
                try {
                    $tls.AuthenticateAsClientAsync($tlsOptions, $deadline.Token).GetAwaiter().GetResult() | Out-Null
                }
                finally { $tls.Dispose() }
                break
            }
            catch [Net.Sockets.SocketException] {
                $deadline.Token.ThrowIfCancellationRequested()
                Start-Sleep -Milliseconds 250
            }
            finally { $probe.Dispose() }
        }
    }
    catch [OperationCanceledException] { throw 'The loopback broker did not complete TLS readiness within ten seconds.' }
    catch [Security.Authentication.AuthenticationException] { throw 'The loopback broker did not present a valid fixture TLS certificate.' }
    finally { $deadline.Dispose() }

    $env:XREGISTRY_TEST_MQTT_BROKER = "mqtts://localhost:$port"
    if ($PSCmdlet.ParameterSetName -eq 'Command') {
        & $FixtureCommand @FixtureArguments
        if ($LASTEXITCODE -ne 0) { throw 'The command using the authenticated MQTT fixture failed.' }
        return
    }
    if ($fullNativeSuite) {
        python (Join-Path $PSScriptRoot 'run_native_suites.py') --framework $Framework --rid $RuntimeIdentifier `
            --project XRegistry.Federation.Tests --artifacts-root $ArtifactsRoot --work-root $ScratchRoot `
            --check-discovery --report-observed-test-ids
        if ($LASTEXITCODE -ne 0) { throw 'Complete Federation Native AOT suite failed.' }
        return
    }
    $methods = @(
        'BrokerEnforcesPublisherRolesAndDeploymentConvergesAfterLostCommitReply',
        'NativePagesTraverseAnAuthenticatedBroker',
        'CommittedEventsUseDedicatedStructuredPublicationsAndNativeReadAddresses',
        'CaseDistinctBrokerViewsServeOnlyTheirOwnTopicsAndExactIds',
        'BrokerResourceDeleteDistinguishesEmptyAndOmittedMapsAndChecksMetaEpochAtomically',
        'BrokerOriginsSeparateServingCatalogAndRegistryIdentityDisclosure',
        'PublicationSnapshotReplaysExactObjectsThroughAnAuthenticatedBroker',
        'ProducerOwnedShortCollectionTraversesAnAuthenticatedBrokerWithoutReResolution'
    )
    $cases = 9
    if ($env:XREGISTRY_TEST_MQTT_PAHO) {
        $methods += @('ReaderVerifiesShortFormsAndNativeReadsFromAnIndependentMqttProducer',
            'IndependentMqttRequesterVerifiesShortAndNativeReadsFromTheDotnetHost',
            'IndependentSubscriberSendsTheExactResolvedSharedFilter')
        $cases += 3
    }
    $options = @('--treenode-filter', ('/*/*/*/(' + ($methods -join '|') + ')'),
        '--zero-tests-policy', 'strict', '--no-ansi')
    if ($NativeTestHost) {
        & $NativeTestHost @options --minimum-expected-tests $cases
    }
    else {
        dotnet test --project (Join-Path $root 'tests\XRegistry.Federation.Tests\XRegistry.Federation.Tests.csproj') `
            -c Release @options --minimum-expected-tests ($cases * 2) --max-parallel-test-modules 1
    }
    if ($LASTEXITCODE -ne 0) { throw 'Authenticated MQTT broker fixture failed.' }
}
finally {
    try {
        if ($brokerProcess) {
            try {
                if (!$brokerProcess.HasExited) {
                    Stop-Process -Id $brokerProcess.Id
                    if (!$brokerProcess.WaitForExit(5000)) { throw 'The Windows broker did not stop.' }
                }
            }
            finally { $brokerProcess.Dispose() }
        }
        if ($created) {
            & $ContainerRuntime rm -f $name | Out-Null
            if ($LASTEXITCODE -ne 0) { Write-Warning "Could not remove broker container $name." }
        }
        foreach ($file in @('ca.pem', 'key.pem', 'mosquitto.conf', 'acl', 'passwords')) {
            $path = Join-Path $fixture $file
            if (Test-Path -LiteralPath $path) { Remove-Item -LiteralPath $path }
        }
        Remove-Item -LiteralPath $fixture
    }
    finally {
        if ($certificate) { $certificate.Dispose() }
        foreach ($key in $originalEnvironment.Keys) {
            [Environment]::SetEnvironmentVariable($key, $originalEnvironment[$key])
        }
    }
}
