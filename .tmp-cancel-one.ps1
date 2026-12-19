$ErrorActionPreference = 'Continue'
[System.Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
$envContent = wsl -d tastile-perm -- cat /root/tastile/tastile-root/.tmp/perm/owner.env
$email=''; $pw=''
foreach ($line in $envContent) {
  if ($line -match '^PERM_OWNER_EMAIL=(.*)$') { $email=$Matches[1].Trim() }
  if ($line -match '^PERM_OWNER_PASSWORD=(.*)$') { $pw=$Matches[1].Trim() }
}
$sign = Invoke-WebRequest -Method Post -Uri 'https://app.localhost/api/auth/sign-in/email' -ContentType 'application/json' -Body (@{email=$email;password=$pw}|ConvertTo-Json) -UseBasicParsing
$session=''
foreach ($c in @($sign.Headers['Set-Cookie'])) { foreach ($part in @($c -split ',')) { if ($part -match 'session_token=([^;]+)') { $session=$Matches[1] } } }
$tok = Invoke-RestMethod -Method Post -Uri 'https://app.localhost/api/mobile/api-token' -Headers @{Authorization="Bearer $session"}
$token = $tok.token; if (-not $token) { $token = $tok.api_token }
$h = @{Authorization="Bearer $token"}
$id = '01a2276e-b321-7790-99b2-2ca62940429f'
$detail = Invoke-RestMethod -Uri "http://localhost:31470/v1/source-tiles/$id" -Headers $h
Write-Output "before state=$($detail.source.state) rev=$($detail.source.revision)"
$body = @{ expected_revision=[long]$detail.source.revision; idempotency_key=[guid]::NewGuid().ToString(); observed_at=(Get-Date).ToUniversalTime().ToString('o'); payload=@{reason=1} } | ConvertTo-Json -Depth 6
try {
  $r = Invoke-WebRequest -Method Post -Uri "http://localhost:31470/v1/source-tiles/$id/cancel" -Headers $h -ContentType 'application/json' -Body $body -UseBasicParsing
  Write-Output "cancel status=$($r.StatusCode) body=$($r.Content.Substring(0,[Math]::Min(400,$r.Content.Length)))"
} catch {
  Write-Output "cancel ERR $($_.Exception.Message)"
  $resp=$_.Exception.Response; if ($resp) { $sr=New-Object IO.StreamReader($resp.GetResponseStream()); Write-Output $sr.ReadToEnd() }
}
$detail2 = Invoke-RestMethod -Uri "http://localhost:31470/v1/source-tiles/$id" -Headers $h
Write-Output "after state=$($detail2.source.state) rev=$($detail2.source.revision)"
