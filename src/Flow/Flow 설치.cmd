@echo off
chcp 65001 >nul
title Flow 설치
cd /d "%~dp0"
rem Flow를 이 PC에 설치해요: 시작 메뉴·바탕화면 아이콘, PC를 켜면 자동 실행, Windows 앱 목록에서 제거 가능.
rem 다시 실행하면 최신 코드로 업데이트돼요(설정은 그대로).
powershell.exe -NoProfile -ExecutionPolicy Bypass -File "%~dp0installer\install.ps1"
if errorlevel 1 (
  echo.
  echo 설치하지 못했어요. 위 내용을 확인해 주세요.
  pause
  exit /b 1
)
timeout /t 3 >nul
