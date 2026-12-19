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
foreach ($c in @($sign.Headers['Set-Cookie'])) {
  foreach ($part in @($c -split ',')) {
    if ($part -match 'session_token=([^;]+)') { $session = $Matches[1] }
  }
}
$tokResp = Invoke-RestMethod -Method Post -Uri "$web/api/mobile/api-token" -Headers @{ Authorization = "Bearer $session" }
$token = $tokResp.token; if (-not $token) { $token = $tokResp.api_token }
$h = @{ Authorization = "Bearer $token" }
$ids = @(
  '01a2239e-bbe5-7802-8c65-391bb6b92eb2',
  '01a223af-1729-74e2-928c-9a33d23317c8',
  '01a2276e-b321-7790-99b2-2ca62940429f',
  '01a2276f-68d2-7b13-be0c-0d67af5ab453',
  '01a22771-dc31-7782-8ab9-d5b3688910df',
  '01a22772-9409-7a13-aef5-7d4aa4dacf50',
  '01a22773-8464-7120-ae32-7407494faea9',
  '01a2277e-f0e8-7850-a384-84f9371232dd'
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
