@echo off
chcp 65001 >nul
title Flow
cd /d "%~dp0"

tasklist /fi "imagename eq Flow.exe" | find /i "Flow.exe" >nul
if not errorlevel 1 (
  echo Flow가 이미 켜져 있어요. 작업표시줄 오른쪽 트레이의 해 모양 아이콘을 확인하세요.
  timeout /t 4 >nul
  exit /b
)

tasklist /fi "imagename eq BetterLyrics.WinUI3.exe" | find /i "BetterLyrics" >nul
if not errorlevel 1 echo [알림] BetterLyrics가 켜져 있어요. 헷갈리지 않게 트레이에서 꺼 주세요.

echo Flow를 준비하는 중이에요. 처음 한 번은 1~2분 걸려요...
dotnet build "Flow.App\Flow.App.csproj" -c Debug -p:Platform=x64 -r win-x64 -v q -nologo
if errorlevel 1 (
  echo.
  echo 빌드에 실패했어요. 위에 나온 빨간 오류를 복사해서 알려 주세요.
  pause
  exit /b 1
)

start "" "Flow.App\bin\x64\Debug\net10.0-windows10.0.26100.0\win-x64\Flow.exe"
