@echo off
chcp 65001 >nul
title ExpertNormCAD - Первичная настройка администратора
echo Выберите отдельную защищённую папку для ключа администратора.
echo Не выбирайте папку исходников или папку пользовательской программы.
set /p KEYDIR=Полный путь к защищённой папке: 
if "%KEYDIR%"=="" goto end
LicenseIssuer.exe init "%KEYDIR%"
echo.
pause
:end
