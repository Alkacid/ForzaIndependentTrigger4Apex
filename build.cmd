@echo off
cd /d "%~dp0"
"%SystemRoot%\Microsoft.NET\Framework64\v4.0.30319\csc.exe" /nologo /codepage:65001 /optimize+ /r:System.Web.Extensions.dll /out:ForzaIndependent.exe Engine.cs Program.cs
exit /b %errorlevel%
