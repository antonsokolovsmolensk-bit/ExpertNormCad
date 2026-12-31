@echo off
chcp 65001 >nul
title ExpertNormCAD - Выдача лицензии
set /p KEYDIR=Путь к защищённой папке с ключом администратора: 
set /p HWID=Код оборудования пользователя: 
if "%KEYDIR%"=="" goto end
if "%HWID%"=="" goto end
LicenseIssuer.exe issue "%KEYDIR%" "%HWID%"
echo.
pause
:end
