# Compila o PokeIdleMulti.exe usando o csc do .NET Framework (já vem no Windows).
$ErrorActionPreference = 'Stop'
$root = $PSScriptRoot
$pkg  = Join-Path $root 'deps\pkg'
$out  = Join-Path $root 'bin'
$fw   = 'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
New-Item -ItemType Directory -Force $out | Out-Null

# SDK do WebView2 (NuGet): baixa na primeira compilação
if (-not (Test-Path "$pkg\lib\net462\Microsoft.Web.WebView2.Core.dll")) {
  New-Item -ItemType Directory -Force $pkg | Out-Null
  $nupkg = Join-Path $root 'deps\webview2.zip'
  [Net.ServicePointManager]::SecurityProtocol = [Net.SecurityProtocolType]::Tls12
  Invoke-WebRequest 'https://www.nuget.org/api/v2/package/Microsoft.Web.WebView2/1.0.4370.26' -OutFile $nupkg -UseBasicParsing
  Expand-Archive $nupkg $pkg -Force
}

Copy-Item "$pkg\lib\net462\Microsoft.Web.WebView2.Core.dll"     $out -Force
Copy-Item "$pkg\lib\net462\Microsoft.Web.WebView2.WinForms.dll" $out -Force
Copy-Item "$pkg\runtimes\win-x64\native\WebView2Loader.dll"     $out -Force

& "$fw\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 `
  /out:"$out\PokeIdleMulti.exe" `
  /r:System.dll /r:System.Drawing.dll /r:System.Windows.Forms.dll `
  /r:System.IO.Compression.dll /r:System.IO.Compression.FileSystem.dll /r:System.Web.Extensions.dll `
  "/r:$fw\WPF\WindowsBase.dll" `
  "/r:$out\Microsoft.Web.WebView2.Core.dll" "/r:$out\Microsoft.Web.WebView2.WinForms.dll" `
  "$root\src\Program.cs"
if ($LASTEXITCODE -ne 0) { throw "Falha na compilacao" }

Copy-Item "$root\assets\fundo.jpg" $out -Force

# extensão /hunt (descompactada) ao lado do exe
$ext = Join-Path $out 'extensions\hunt'
if (Test-Path $ext) { Remove-Item -Recurse -Force -LiteralPath $ext }
New-Item -ItemType Directory -Force $ext | Out-Null
Copy-Item "$root\extensions\hunt\*" $ext -Recurse -Force
Write-Host "OK -> $out\PokeIdleMulti.exe"
