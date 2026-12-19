$ErrorActionPreference = 'Continue'
[System.Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
$envContent = wsl -d tastile-perm -- cat /root/tastile/tastile-root/.tmp/perm/owner.env
$email = ''; $pw = ''
foreach ($line in $envContent) {
  if ($line -match '^PERM_OWNER_EMAIL=(.*)$') { $email = $Matches[1].Trim() }
  if ($line -match '^PERM_OWNER_PASSWORD=(.*)$') { $pw = $Matches[1].Trim() }
}
$web = 'https://app.localhost'
$api = 'http://localhost:31470'
$sign = Invoke-WebRequest -Method Post -Uri "$web/api/auth/sign-in/email" -ContentType 'application/json' -Body (@{ email = $email; password = $pw } | ConvertTo-Json) -UseBasicParsing
$session = ''
$cookies = @($sign.Headers['Set-Cookie'])
foreach ($c in $cookies) {
  foreach ($part in @($c -split ',')) {
    if ($part -match 'session_token=([^;]+)') { $session = $Matches[1] }
  }
}
if (-not $session) { Write-Output "NO_SESSION cookie=[$($cookies -join '|')]"; exit 1 }
$tokResp = Invoke-RestMethod -Method Post -Uri "$web/api/mobile/api-token" -Headers @{ Authorization = "Bearer $session" }
$token = $tokResp.token
if (-not $token) { $token = $tokResp.api_token }
if (-not $token) { Write-Output "NO_TOKEN $($tokResp | ConvertTo-Json -Compress)"; exit 1 }
$h = @{ Authorization = "Bearer $token" }
$ids = @(
  '01a22482-8621-7d93-bcfe-6ec64718be09',
  '01a2248d-af87-7722-899a-58ee21a84f44',
  '01a23878-89ff-7173-8bf2-a5b5e5ee3c6f',
  '01a23892-3103-7340-8dd7-27db790373f9',
  '01a2389b-d516-78d3-8f2d-1d5ca9fde98c',
  '01a2389c-d360-7721-a4c6-687d8ab8fa76'
)
foreach ($id in $ids) {
  try {
    $detail = Invoke-RestMethod -Uri "$api/v1/source-tiles/$id" -Headers $h
    $rev = [long]$detail.source.revision
    $body = @{
      expected_revision = $rev
      idempotency_key  = [guid]::NewGuid().ToString()
      observed_at      = (Get-Date).ToUniversalTime().ToString('o')
      payload          = @{ reason = 1 }
    } | ConvertTo-Json -Depth 6
    $r = Invoke-RestMethod -Method Post -Uri "$api/v1/source-tiles/$id/cancel" -Headers $h -ContentType 'application/json' -Body $body
    Write-Output "$id cancel OK revision=$($r.revision)"
  } catch {
    Write-Output "$id cancel FAIL $($_.Exception.Message)"
  }
}
