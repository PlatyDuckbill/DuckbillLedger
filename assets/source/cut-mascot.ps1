param([string]$Src,[string]$Fence,[string]$Out,[int]$Dark=80,[int]$SeedMaxY=99999)
# 울타리 다각형 안에서 진한 윤곽선 바깥을 채우기로 지워 캐릭터만 남긴다. 원본은 읽기만 한다.
Add-Type -AssemblyName System.Drawing
$b=[Drawing.Bitmap]::new($Src); $w=$b.Width; $h=$b.Height
$full=[Drawing.Rectangle]::new(0,0,$w,$h)
$px=[byte[]]::new($w*$h*4)
$l=$b.LockBits($full,'ReadOnly','Format32bppArgb'); [Runtime.InteropServices.Marshal]::Copy($l.Scan0,$px,0,$px.Length); $b.UnlockBits($l); $b.Dispose()
$m=[Drawing.Bitmap]::new($w,$h,'Format32bppArgb'); $g=[Drawing.Graphics]::FromImage($m); $g.SmoothingMode='AntiAlias'; $g.PixelOffsetMode='Half'
$pts=[Drawing.PointF[]]($Fence -split '\s+' | Where-Object {$_} | ForEach-Object { $a=$_ -split ','; [Drawing.PointF]::new([float]$a[0],[float]$a[1]) })
$g.FillPolygon([Drawing.Brushes]::White,$pts); $g.Dispose()
$fx=[byte[]]::new($w*$h*4)
$l=$m.LockBits($full,'ReadOnly','Format32bppArgb'); [Runtime.InteropServices.Marshal]::Copy($l.Scan0,$fx,0,$fx.Length); $m.UnlockBits($l)
Add-Type -TypeDefinition @"
using System; using System.Collections.Generic;
public static class DuckCut { public static byte[] Run(byte[] p, byte[] f, int w, int h, int dark, int sy){
 int n=w*h; var lum=new double[n]; var flood=new bool[n]; var q=new Queue<int>();
 for(int i=0;i<n;i++){ double a=p[i*4+3]/255.0; lum[i]=(0.114*p[i*4]+0.587*p[i*4+1]+0.299*p[i*4+2])*a+255*(1-a); }
 for(int y=1;y<Math.Min(h-1,sy);y++)for(int x=1;x<w-1;x++){int i=y*w+x; if(f[i*4+3]==0||lum[i]<=dark)continue; if(f[(i-1)*4+3]==0||f[(i+1)*4+3]==0||f[(i-w)*4+3]==0||f[(i+w)*4+3]==0){flood[i]=true;q.Enqueue(i);}}
 int[] d={-1,1,-w,w};
 while(q.Count>0){int i=q.Dequeue(); int x=i%w,y=i/w; if(x<1||y<1||x>=w-1||y>=h-1)continue; foreach(int k in d){int j=i+k; if(!flood[j]&&f[j*4+3]>0&&lum[j]>dark){flood[j]=true;q.Enqueue(j);}}}
 var o=(byte[])p.Clone();
 for(int y=0;y<h;y++)for(int x=0;x<w;x++){int i=y*w+x; double a=p[i*4+3]/255.0; double c=f[i*4+3]/255.0;
  if(flood[i]){ double bg=0,ol=1e9; int oi=-1; for(int dy=-3;dy<=3;dy++)for(int dx=-3;dx<=3;dx++){int X=x+dx,Y=y+dy; if(X<0||Y<0||X>=w||Y>=h)continue; int j=Y*w+X; if(flood[j]){ if(lum[j]>bg)bg=lum[j]; } else if(f[j*4+3]>200&&dx*dx+dy*dy<=5&&lum[j]<ol){ol=lum[j];oi=j;} }
   if(oi<0||bg-ol<20){a=0;} else { a=Math.Max(0,Math.Min(1,(bg-lum[i])/(bg-ol))); if(a<0.12)a=0; for(int k=0;k<3;k++)o[i*4+k]=p[oi*4+k]; } }
  o[i*4+3]=(byte)Math.Round(255*Math.Min(a,c)); if(o[i*4+3]==0){o[i*4]=o[i*4+1]=o[i*4+2]=0;} }
 return o; } }
"@
$r=[DuckCut]::Run($px,$fx,$w,$h,$Dark,$SeedMaxY)
$l=$m.LockBits($full,'WriteOnly','Format32bppArgb'); [Runtime.InteropServices.Marshal]::Copy($r,0,$l.Scan0,$r.Length); $m.UnlockBits($l)
$m.Save($Out); $m.Dispose()


