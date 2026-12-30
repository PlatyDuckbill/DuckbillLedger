param([Parameter(Mandatory)][string]$Svg,[Parameter(Mandatory)][string]$OutDir,[Parameter(Mandatory)][string]$Name,
  [string]$Edge='C:/Program Files (x86)/Microsoft/Edge/Application/msedge.exe')
# SVG를 1254px 투명 PNG로 그린 뒤 그림 경계에 맞춰 최소 7% 여백의 512px 아이콘과 축소본을 만든다.
$ErrorActionPreference='Stop'
Add-Type -AssemblyName System.Drawing
New-Item -ItemType Directory -Force $OutDir | Out-Null
$OutDir=(Resolve-Path $OutDir).Path
$master=Join-Path $OutDir "$Name-master.png"
$tempProfile=Join-Path ([IO.Path]::GetTempPath()) ("duckicon-"+[guid]::NewGuid().ToString('N'))
$before=if(Test-Path $master){(Get-Item $master).LastWriteTimeUtc}else{[datetime]::MinValue}
$url=([Uri](Resolve-Path $Svg).Path).AbsoluteUri
$p=Start-Process $Edge -PassThru -ArgumentList @('--headless=new','--disable-gpu','--no-first-run','--disable-extensions','--disable-background-networking','--hide-scrollbars','--allow-file-access-from-files','--force-device-scale-factor=1','--default-background-color=00000000',"--user-data-dir=`"$tempProfile`"",'--window-size=1254,1254',"--screenshot=`"$master`"",$url)
if(-not $p.WaitForExit(45000)){ $p.Kill($true) }
if(-not (Test-Path $master) -or (Get-Item $master).LastWriteTimeUtc -le $before){ throw 'Edge가 PNG를 만들지 못했습니다.' }
for($i=0;$i -lt 10 -and (Test-Path $tempProfile);$i++){ try{ Remove-Item $tempProfile -Recurse -Force -ErrorAction Stop }catch{ Start-Sleep -Milliseconds 400 } }
$b=[Drawing.Bitmap]::new($master); $w=$b.Width; $h=$b.Height
$l=$b.LockBits([Drawing.Rectangle]::new(0,0,$w,$h),'ReadOnly','Format32bppArgb'); $a=[byte[]]::new($w*$h*4)
[Runtime.InteropServices.Marshal]::Copy($l.Scan0,$a,0,$a.Length); $b.UnlockBits($l)
$x0=$w;$y0=$h;$x1=0;$y1=0
for($y=0;$y -lt $h;$y+=1){ for($x=0;$x -lt $w;$x+=1){ if($a[($y*$w+$x)*4+3] -gt 16){ if($x -lt $x0){$x0=$x}; if($x -gt $x1){$x1=$x}; if($y -lt $y0){$y0=$y}; if($y -gt $y1){$y1=$y} } } }
$cw=$x1-$x0+1; $ch=$y1-$y0+1
"${w}x${h} 경계 $x0,$y0 ${cw}x${ch}"
foreach($s in 512,128,64,40){
  $k=$s*0.86/[math]::Max($cw,$ch); $dw=$cw*$k; $dh=$ch*$k
  $o=[Drawing.Bitmap]::new($s,$s,'Format32bppArgb'); $g=[Drawing.Graphics]::FromImage($o)
  $g.InterpolationMode='HighQualityBicubic'; $g.PixelOffsetMode='HighQuality'; $g.CompositingQuality='HighQuality'
  $g.DrawImage($b,[Drawing.RectangleF]::new(($s-$dw)/2,($s-$dh)/2,$dw,$dh),[Drawing.RectangleF]::new($x0,$y0,$cw,$ch),'Pixel')
  $o.Save((Join-Path $OutDir "$Name-$s.png")); $g.Dispose(); $o.Dispose()
}
$b.Dispose()
