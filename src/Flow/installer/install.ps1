# Flow 설치 (이 PC 사용자용, 관리자 권한 필요 없음). "Flow 설치.cmd"가 실행해요.
# 1) Flow를 새로 빌드  2) %LOCALAPPDATA%\Programs\Flow 에 복사  3) 시작 메뉴·바탕화면 아이콘
# 4) PC를 켜면 자동 실행(처음 설치 때 기본값)  5) Windows '앱 제거' 목록에 등록  6) Flow 실행
$ErrorActionPreference = 'Stop'
$here = Split-Path -Parent $MyInvocation.MyCommand.Path
$project = Join-Path $here '..\Flow.App\Flow.App.csproj'
$dest = Join-Path $env:LOCALAPPDATA 'Programs\Flow'
$exe = Join-Path $dest 'Flow.exe'
$publish = Join-Path $env:TEMP 'FlowPublish'
$log = Join-Path $env:LOCALAPPDATA 'Flow\logs\install.log'
New-Item -ItemType Directory -Force -Path (Split-Path $log) | Out-Null

function Say($text) { Write-Host $text }

function Close-Flow {
    # Every running Flow (installed or a development build) is asked to close itself first: they share one
    # single-instance lock, so a leftover one would swallow the new app's start.
    $running = @(Get-CimInstance Win32_Process -Filter "Name='Flow.exe'" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath })
    foreach ($p in $running) { try { Start-Process -FilePath $p.ExecutablePath -ArgumentList '--quit' -WindowStyle Hidden } catch {} }
    foreach ($p in $running) {
        $proc = Get-Process -Id $p.ProcessId -ErrorAction SilentlyContinue
        if (!$proc) { continue }
        $done = $false
        try { $done = $proc.WaitForExit(12000) } catch {}
        if (!$done) { & cmd.exe /c "taskkill /PID $($p.ProcessId) /F >nul 2>&1"; Start-Sleep -Milliseconds 800 }
        if (Get-Process -Id $p.ProcessId -ErrorAction SilentlyContinue) {
            throw "Flow(PID $($p.ProcessId))를 닫지 못했어요. 트레이 아이콘 우클릭 → Flow 끝내기 후 다시 실행해 주세요."
        }
    }
}

Say 'Flow를 빌드하는 중이에요. 처음 한 번은 몇 분 걸려요...'
if (Test-Path $publish) { Remove-Item $publish -Recurse -Force }
# Native tools report through exit codes; their stderr must not count as a PowerShell error.
$ErrorActionPreference = 'Continue'
& cmd.exe /c "dotnet publish `"$project`" -c Release -r win-x64 -p:Platform=x64 --self-contained true -o `"$publish`" -v q -nologo > `"$log`" 2>&1"
$code = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($code -ne 0) { Get-Content $log | Select-Object -Last 30; throw "빌드에 실패했어요. 기록: $log" }

Say '켜져 있는 Flow를 닫는 중...'
Close-Flow

Say "설치하는 중: $dest"
New-Item -ItemType Directory -Force -Path $dest | Out-Null
$ErrorActionPreference = 'Continue'
& robocopy.exe $publish $dest /MIR /NFL /NDL /NJH /NJS /NP /R:3 /W:1 | Out-Null
$copy = $LASTEXITCODE
$ErrorActionPreference = 'Stop'
if ($copy -ge 8) { throw "파일을 복사하지 못했어요 (robocopy $copy)." }
Copy-Item (Join-Path $here 'uninstall.ps1') (Join-Path $dest 'uninstall.ps1') -Force
# Built from this folder's code: Flow must not replace it with the GitHub build (FlowSetup.exe removes this marker).
Set-Content -Path (Join-Path $dest 'local-build') -Value 'Installed by Flow 설치.cmd' -Encoding UTF8
Remove-Item $publish -Recurse -Force -ErrorAction SilentlyContinue

$shell = New-Object -ComObject WScript.Shell
foreach ($folder in @([Environment]::GetFolderPath('Programs'), [Environment]::GetFolderPath('Desktop'))) {
    $lnk = $shell.CreateShortcut((Join-Path $folder 'Flow.lnk'))
    $lnk.TargetPath = $exe
    $lnk.WorkingDirectory = $dest
    $lnk.IconLocation = "$exe,0"
    $lnk.Description = 'Flow - 음악과 가사'
    $lnk.Save()
}

# Start with Windows: on for a new install; a choice made later in Flow's settings is kept.
$flowKey = 'HKCU:\Software\Flow'
New-Item -Path $flowKey -Force | Out-Null
if ($null -eq (Get-ItemProperty -Path $flowKey -Name InstallerAutostart -ErrorAction SilentlyContinue)) {
    New-ItemProperty -Path $flowKey -Name InstallerAutostart -PropertyType DWord -Value 1 -Force | Out-Null
}
$run = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Run'
$current = (Get-ItemProperty -Path $run -Name Flow -ErrorAction SilentlyContinue).Flow
if ((Get-ItemProperty -Path $flowKey -Name InstallerAutostart).InstallerAutostart -eq 1 -or $current) {
    Set-ItemProperty -Path $run -Name Flow -Value "`"$exe`" --autostart"
}

$version = (Get-Item $exe).VersionInfo.ProductVersion
$uninstallKey = 'HKCU:\Software\Microsoft\Windows\CurrentVersion\Uninstall\{6E3C1F0A-4B7D-4C2E-9A51-2F8D7B1C9E40}_is1'
New-Item -Path $uninstallKey -Force | Out-Null
$values = @{
    DisplayName = 'Flow'; DisplayIcon = $exe; DisplayVersion = "$version"; Publisher = 'Flow'
    InstallLocation = $dest
    UninstallString = "powershell.exe -NoProfile -ExecutionPolicy Bypass -WindowStyle Hidden -File `"$dest\uninstall.ps1`""
}
foreach ($k in $values.Keys) { Set-ItemProperty -Path $uninstallKey -Name $k -Value $values[$k] }
New-ItemProperty -Path $uninstallKey -Name NoModify -PropertyType DWord -Value 1 -Force | Out-Null
New-ItemProperty -Path $uninstallKey -Name NoRepair -PropertyType DWord -Value 1 -Force | Out-Null
$size = [int]((Get-ChildItem $dest -Recurse -File | Measure-Object Length -Sum).Sum / 1KB)
New-ItemProperty -Path $uninstallKey -Name EstimatedSize -PropertyType DWord -Value $size -Force | Out-Null

Say '설치를 마쳤어요. Flow를 시작해요.'
Start-Process -FilePath $exe
