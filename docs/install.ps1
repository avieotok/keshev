# התקנה או עדכון של קשב ב-Windows: מוריד מ-GitHub, בודק, מחליף את הישן ומפעיל
& {
  $ErrorActionPreference = 'Stop'
  $site = 'https://github.com/avieotok/keshev/releases/latest/download'
  $t = Join-Path $env:TEMP ('keshev-' + [guid]::NewGuid().ToString('N'))
  function Say($text, $icon) {
    if ($env:KESHEV_TEST) { return }
    Add-Type -AssemblyName System.Windows.Forms
    [void][Windows.Forms.MessageBox]::Show($text, 'קשב', 'OK', $icon, 'Button1', 'RtlReading, RightAlign, DefaultDesktopOnly')
  }
  try {
    [Net.ServicePointManager]::SecurityProtocol = [Net.ServicePointManager]::SecurityProtocol -bor 3072
    if (-not [Environment]::Is64BitOperatingSystem) { throw 'קשב צריך Windows של 64 ביט.' }
    [void](New-Item -ItemType Directory $t)
    $web = New-Object Net.WebClient
    if ($web.Proxy) { $web.Proxy.Credentials = [Net.CredentialCache]::DefaultCredentials }
    Write-Host '1/3  Downloading Keshev...' -ForegroundColor Cyan
    $web.DownloadFile("$site/update.txt", "$t\update.txt"); $web.DownloadFile("$site/Keshev-Windows.zip", "$t\k.zip")
    $info = @{}; Get-Content "$t\update.txt" | ForEach-Object { $k, $v = $_ -split '=', 2; if ($v) { $info[$k] = $v.Trim() } }
    if ((Get-FileHash "$t\k.zip" -Algorithm SHA256).Hash -ne $info['windows']) { throw 'הקובץ שירד לא תקין. נסה שוב.' }
    Expand-Archive "$t\k.zip" "$t\x"
    Write-Host '2/3  Closing the old version...' -ForegroundColor Cyan
    Get-Process Keshev -ErrorAction SilentlyContinue | Stop-Process -Force; Start-Sleep 2
    Write-Host '3/3  Installing...' -ForegroundColor Cyan
    $dir = Join-Path $env:LOCALAPPDATA 'Keshev'; [void](New-Item -ItemType Directory $dir -Force); $exe = Join-Path $dir 'Keshev.exe'
    Copy-Item "$t\x\Keshev.exe" $exe -Force
    $lnk = (New-Object -ComObject WScript.Shell).CreateShortcut((Join-Path ([Environment]::GetFolderPath('Desktop')) 'Keshev.lnk'))
    $lnk.TargetPath = $exe; $lnk.Save()
    Start-Process $exe; Start-Sleep 4
    if (-not (Get-Process Keshev -ErrorAction SilentlyContinue)) { throw 'האפליקציה נסגרה מיד. ייתכן שהאנטי וירוס חסם אותה.' }
    Write-Host ('OK - Keshev ' + $info['version'] + ' is installed and running.') -ForegroundColor Green
    Say ('קשב גרסה ' + $info['version'] + " מותקן ופתוח.`nנוסף גם קיצור דרך בשם Keshev על שולחן העבודה.") 'Information'
  } catch {
    Write-Host ('FAILED: ' + $_.Exception.Message) -ForegroundColor Red
    Say ("ההתקנה לא הצליחה:`n" + $_.Exception.Message + "`n`nצלם את ההודעה ושלח ל-Claude.") 'Error'
  } finally { Remove-Item $t -Recurse -Force -ErrorAction SilentlyContinue }
}
