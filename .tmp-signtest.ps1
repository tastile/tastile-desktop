$ErrorActionPreference = 'Continue'
[System.Net.ServicePointManager]::ServerCertificateValidationCallback = { $true }
$envContent = wsl -d tastile-perm -- cat /root/tastile/tastile-root/.tmp/perm/owner.env
$email = ''; $pw = ''
foreach ($line in $envContent) {
  if ($line -match '^PERM_OWNER_EMAIL=(.*)$') { $email = $Matches[1].Trim() }
  if ($line -match '^PERM_OWNER_PASSWORD=(.*)$') { $pw = $Matches[1].Trim() }
}
Write-Output "email=[$email] pwlen=$($pw.Length)"
try {
  $r = Invoke-WebRequest -Method Post -Uri 'https://app.localhost/api/auth/sign-in/email' -ContentType 'application/json' -Body (@{ email = $email; password = $pw } | ConvertTo-Json) -UseBasicParsing
  Write-Output "STATUS $($r.StatusCode)"
} catch {
  Write-Output "ERR $($_.Exception.Message)"
  $resp = $_.Exception.Response
  if ($resp) { $sr = New-Object IO.StreamReader($resp.GetResponseStream()); Write-Output $sr.ReadToEnd() }
}
