#requires -Version 7.2
# Run in the Windows account holding the release key. VerifyOnly needs only the public key.
using namespace System.Security.Cryptography

[CmdletBinding()]
param(
    [Parameter(Mandatory)][string]$Payload,
    [Parameter(Mandatory)][ValidatePattern('^[0-9a-fA-F]{64}$')][string]$ExpectedSha256,
    [switch]$VerifyOnly
)

$ErrorActionPreference = 'Stop'
$payloadPath = (Get-Item -LiteralPath $Payload).FullName
$bytes = [IO.File]::ReadAllBytes($payloadPath)
$digest = [Convert]::ToHexString([SHA256]::HashData($bytes))
if ($digest -ne $ExpectedSha256) { throw 'Payload differs from the approved SHA-256.' }
$manifest = Join-Path ([IO.Path]::GetDirectoryName($payloadPath)) 'ff-acp-update.json'
$publicPath = Join-Path $PSScriptRoot '../docs/update-public.pem'
$anchor = '6D7F4B75A6763E59C59C2C249E0F6C5CF2EBA27847FDCFA2C0AABE73D56DD345'
$format = [DSASignatureFormat]::Rfc3279DerSequence
$encoded = [Convert]::ToBase64String($bytes)
$verifier = [ECDsa]::Create()
try {
    $verifier.ImportFromPem([IO.File]::ReadAllText($publicPath))
    if ([Convert]::ToHexString([SHA256]::HashData($verifier.ExportSubjectPublicKeyInfo())) -ne $anchor) {
        throw 'The repository public key does not match the release trust anchor.'
    }
    if ($VerifyOnly -or [IO.File]::Exists($manifest)) {
        $envelope = [IO.File]::ReadAllText($manifest) | ConvertFrom-Json
        if ($envelope.payload -cne $encoded -or !$verifier.VerifyData($bytes,
                [Convert]::FromBase64String($envelope.signature), [HashAlgorithmName]::SHA256, $format)) {
            throw 'The manifest does not verify against this payload and the release public key.'
        }
    } else {
        $key = [CngKey]::Open('FF.AgentCollaboration.GitHub.Release.ECDSA.P256',
            [CngProvider]::MicrosoftSoftwareKeyStorageProvider)
        try {
            $signer = [ECDsaCng]::new($key)
            try {
                if ([Convert]::ToHexString([SHA256]::HashData($signer.ExportSubjectPublicKeyInfo())) -ne $anchor) {
                    throw 'The CNG key does not match the release trust anchor.'
                }
                $signature = $signer.SignData($bytes, [HashAlgorithmName]::SHA256, $format)
            } finally { $signer.Dispose() }
        } finally { $key.Dispose() }
        if (!$verifier.VerifyData($bytes, $signature, [HashAlgorithmName]::SHA256, $format)) {
            throw 'Signature verification failed.'
        }
        $envelope = [ordered]@{payload=$encoded; signature=[Convert]::ToBase64String($signature)}
        $temporary = "$manifest.$([Guid]::NewGuid().ToString('N')).tmp"
        try {
            [IO.File]::WriteAllText($temporary, ($envelope | ConvertTo-Json -Compress), [Text.UTF8Encoding]::new($false))
            [IO.File]::Move($temporary, $manifest)
        } finally { [IO.File]::Delete($temporary) }
    }
    [pscustomobject]@{Manifest=$manifest; PayloadSha256=$digest; ManifestSha256=(Get-FileHash -LiteralPath $manifest).Hash}
} finally { $verifier.Dispose() }
