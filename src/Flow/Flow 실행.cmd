@echo off
chcp 65001 >nul
title Flow
cd /d "%~dp0"

rem 남아 있는 Flow(이전 버전 포함)를 먼저 끕니다. 켜진 채로는 새로 빌드할 수 없어요.
tasklist /fi "imagename eq Flow.exe" | find /i "Flow.exe" >nul
if not errorlevel 1 (
  echo 이전에 켜 둔 Flow를 끄는 중이에요...
  taskkill /im Flow.exe /f >nul 2>&1
  timeout /t 1 >nul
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
