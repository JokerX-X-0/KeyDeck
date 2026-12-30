@echo off
setlocal
cd /d "%~dp0"
set "NET=%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319"
set "CSC=%NET%\csc.exe"
if not exist "%CSC%" (
  echo Windows x64 and .NET Framework 4.8 are required.
  exit /b 1
)
set FLAGS=/nologo /codepage:65001 /optimize+ /platform:x64 /resource:src\Main.xaml,Main.xaml /r:System.Net.Http.dll /r:System.Security.dll /r:System.Web.Extensions.dll /r:System.Xaml.dll /r:System.Windows.Forms.dll /r:System.Drawing.dll /r:Microsoft.CSharp.dll
set FLAGS=%FLAGS% /r:"%NET%\WPF\WindowsBase.dll" /r:"%NET%\WPF\PresentationCore.dll" /r:"%NET%\WPF\PresentationFramework.dll"
if not exist dist mkdir dist
if not exist work mkdir work
"%CSC%" /nologo /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /out:work\RestoreWebView.exe tools\RestoreWebView.cs
if errorlevel 1 exit /b 1
work\RestoreWebView.exe
if errorlevel 1 exit /b 1
set VIEW=/r:work\Microsoft.Web.WebView2.Core.dll /r:work\Microsoft.Web.WebView2.Wpf.dll
set BUNDLE=/resource:work\Microsoft.Web.WebView2.Core.dll,Microsoft.Web.WebView2.Core.dll /resource:work\Microsoft.Web.WebView2.Wpf.dll,Microsoft.Web.WebView2.Wpf.dll
set BUNDLE=%BUNDLE% /resource:work\WebView2Loader.dll,WebView2Loader.dll /resource:work\WebView2.txt,WebView2.txt /resource:src\Profile.js,Profile.js
"%CSC%" %FLAGS% %VIEW% %BUNDLE% /target:winexe /win32icon:src\KeyDeck.ico /out:dist\KeyDeck.exe src\*.cs
if errorlevel 1 exit /b 1
if /i "%~1"=="test" (
  if not exist work\run mkdir work\run
  copy /y dist\KeyDeck.exe work\run\KeyDeck.exe >nul
  if errorlevel 1 exit /b 1
  "%CSC%" %FLAGS% %VIEW% /target:exe /r:work\run\KeyDeck.exe /out:work\run\Checks.exe tests\*.cs
  if errorlevel 1 exit /b 1
  work\run\Checks.exe
  if errorlevel 1 exit /b 1
)
powershell.exe -NoProfile -Command "$h=[Security.Cryptography.SHA256]::Create().ComputeHash([IO.File]::ReadAllBytes('dist\KeyDeck.exe')); $hex=[BitConverter]::ToString($h).Replace('-','').ToLowerInvariant(); [IO.File]::WriteAllText('dist\SHA256SUMS.txt', $hex+'  KeyDeck.exe'+[Environment]::NewLine); [Console]::WriteLine('Built dist\KeyDeck.exe  SHA256 '+$hex)"
exit /b %errorlevel%
