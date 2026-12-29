$ErrorActionPreference = "Stop"
Set-Location -LiteralPath $PSScriptRoot
Add-Type -AssemblyName System.Drawing
$bmp = [System.Drawing.Bitmap]::new(64,64)
$g = [System.Drawing.Graphics]::FromImage($bmp)
$g.SmoothingMode = "AntiAlias"
$shape = [System.Drawing.Drawing2D.GraphicsPath]::new()
$shape.AddArc(1,1,30,30,180,90)
$shape.AddArc(33,1,30,30,270,90)
$shape.AddArc(33,33,30,30,0,90)
$shape.AddArc(1,33,30,30,90,90)
$shape.CloseFigure()
$g.FillPath([System.Drawing.SolidBrush]::new([System.Drawing.ColorTranslator]::FromHtml("#69E2C4")), $shape)
$pen = [System.Drawing.Pen]::new([System.Drawing.ColorTranslator]::FromHtml("#14212D"),6)
$pen.StartCap = $pen.EndCap = "Round"
$g.DrawLine($pen,16,20,28,32)
$g.DrawLine($pen,16,44,28,32)
$g.DrawLine($pen,34,44,48,44)
$ico=[System.Drawing.Icon]::FromHandle($bmp.GetHicon())
$file=[System.IO.File]::Create("$PSScriptRoot\quota.ico")
$ico.Save($file)
$file.Close()
$g.Dispose()
$bmp.Dispose()
$net = "$env:windir\Microsoft.NET\Framework64\v4.0.30319"
& "$net\csc.exe" /nologo /target:winexe /platform:x64 /optimize+ /codepage:65001 /out:CodexQuota.exe /win32icon:quota.ico /resource:panel.xaml,panel.xaml /r:"$net\WPF\WindowsBase.dll" /r:"$net\WPF\PresentationCore.dll" /r:"$net\WPF\PresentationFramework.dll" /r:System.Xaml.dll /r:System.Web.Extensions.dll /r:System.Windows.Forms.dll /r:System.Security.dll /resource:resume.xaml,resume.xaml Quota.cs Resume.cs
if ($LASTEXITCODE -ne 0) { throw "Build failed" }
