# Flow 제거: Windows '설정 › 앱'에서 Flow를 제거하면 실행돼요.
$ErrorActionPreference = 'Continue'
Add-Type -AssemblyName System.Windows.Forms
$dest = Split-Path -Parent $MyInvocation.MyCommand.Path
$exe = Join-Path $dest 'Flow.exe'

$answer = [System.Windows.Forms.MessageBox]::Show('Flow를 제거할까요?', 'Flow 제거', 'YesNo', 'Question')
if ($answer -ne 'Yes') { exit 1 }

$running = @(Get-CimInstance Win32_Process -Filter "Name='Flow.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath -eq $exe })
if ($running.Count -gt 0) { try { Start-Process -FilePath $exe -ArgumentList '--quit' -WindowStyle Hidden } catch {} }
foreach ($p in $running) {
    $proc = Get-Process -Id $p.ProcessId -ErrorAction SilentlyContinue
    if ($proc -and !$proc.WaitForExit(12000)) { & cmd.exe /c "taskkill /PID $($p.ProcessId) /F >nul 2>&1" }
}

foreach ($folder in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    Remove-Item (Join-Path $folder 'Flow.lnk') -Force -ErrorAction SilentlyContinue
}
Remove-ItemProperty -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run' -Name Flow -ErrorAction SilentlyContinue
Remove-Item -Path 'HKCU:\Software\Flow' -Recurse -Force -ErrorAction SilentlyContinue
Remove-Item -Path 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E3C1F0A-4B7D-4C2E-9A51-2F8D7B1C9E40}_is1' -Recurse -Force -ErrorAction SilentlyContinue

$data = Join-Path $env:LOCALAPPDATA 'Flow'
$wipe = [System.Windows.Forms.MessageBox]::Show("Flow 설정, 가사 저장본, 기록도 지울까요?`n'아니요'를 누르면 다시 설치했을 때 그대로 이어서 쓸 수 있어요.", 'Flow 제거', 'YesNo', 'Question', 'Button2')
if ($wipe -eq 'Yes') { Remove-Item $data -Recurse -Force -ErrorAction SilentlyContinue }

# This script lives in the folder being removed: delete it from a separate process a moment later.
Start-Process -FilePath cmd.exe -ArgumentList "/c timeout /t 2 /nobreak >nul & rmdir /s /q `"$dest`"" -WindowStyle Hidden
