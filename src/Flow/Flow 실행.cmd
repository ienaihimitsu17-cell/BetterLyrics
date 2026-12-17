@echo off
chcp 65001 >nul
title Flow
cd /d "%~dp0"

rem 이 폴더에서 빌드한 Flow에만 종료를 요청하고 저장이 끝날 때까지 기다립니다.
set "FLOW_TARGET=%~dp0Flow.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\Flow.exe"
powershell.exe -NoProfile -NonInteractive -Command ^
  "$target=[IO.Path]::GetFullPath($env:FLOW_TARGET); $code=0;" ^
  "$mine=@(Get-CimInstance Win32_Process -Filter \"Name='Flow.exe'\" -ErrorAction SilentlyContinue | Where-Object { $_.ExecutablePath -and ([IO.Path]::GetFullPath($_.ExecutablePath) -eq $target) });" ^
  "if ($mine.Count -gt 0) { try { Start-Process -FilePath $target -ArgumentList '--quit' -ErrorAction Stop } catch {} };" ^
  "foreach ($m in $mine) {" ^
  " $p=Get-Process -Id $m.ProcessId -ErrorAction SilentlyContinue; if (!$p) {continue};" ^
  " $done=$false; try { $done=$p.WaitForExit(10000) } catch {}; if (!$done) { & taskkill.exe /PID $m.ProcessId /F /T *> $null; Start-Sleep -Milliseconds 800;" ^
  "  if (Get-Process -Id $m.ProcessId -ErrorAction SilentlyContinue) { Write-Host ('Flow PID ' + $m.ProcessId + ' : close failed'); $code=1 } } };" ^
  "exit $code"
if errorlevel 1 (
  echo 이 폴더의 Flow를 닫은 뒤 다시 실행해 주세요. 트레이 아이콘 우클릭 - Flow 끝내기
  pause
  exit /b 1
)

tasklist /fi "imagename eq BetterLyrics.WinUI3.exe" | find /i "BetterLyrics" >nul
if not errorlevel 1 echo [알림] BetterLyrics가 켜져 있어요. 헷갈리지 않게 트레이에서 꺼 주세요.

echo Flow를 준비하는 중이에요. 처음 한 번은 1~2분 걸려요...
rem 빌드 내용은 파일로도 남겨요(창이 금방 닫혀도 나중에 볼 수 있게).
set "BUILDLOG=%LOCALAPPDATA%\Flow\logs\build.log"
if not exist "%LOCALAPPDATA%\Flow\logs" mkdir "%LOCALAPPDATA%\Flow\logs"
dotnet build "Flow.App\Flow.App.csproj" -c Debug -p:Platform=x64 -r win-x64 -v q -nologo -clp:NoSummary > "%BUILDLOG%" 2>&1
if errorlevel 1 (
  type "%BUILDLOG%"
  echo.
  echo 빌드에 실패했어요. 위 내용은 이 파일에도 저장돼 있어요:
  echo %BUILDLOG%
  pause
  exit /b 1
)
findstr /i /c:"warning" /c:"error" "%BUILDLOG%" >nul
if not errorlevel 1 (
  echo.
  echo [참고] 빌드는 됐지만 알림이 있었어요. 내용: %BUILDLOG%
  timeout /t 4 >nul
)

start "" "Flow.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\Flow.exe"
