# HEVC strip fixture

Run in PowerShell from the repository root, with an FFmpeg build that includes libx265. Each 64×16 picture has constant Y, U and V samples. The filter sets plane values directly and x265 encodes them losslessly with one slice per picture and no B frames.

```powershell
$ffmpeg = 'ffmpeg.exe'  # any FFmpeg build with libx265 (a GPL build); only the fixture comes from it
$source = "nullsrc=s=64x16:r=1,format=yuv444p,geq=lum='if(eq(N,0),16,if(eq(N,1),235,if(eq(N,2),81,145)))':cb='if(lt(N,2),128,if(eq(N,2),90,54))':cr='if(lt(N,2),128,if(eq(N,2),240,34))'"
& $ffmpeg -hide_banner -loglevel error -f lavfi -i $source -frames:v 4 -pix_fmt yuv444p -c:v libx265 -x265-params 'lossless=1:ctu=16:bframes=0:scenecut=0:info=0' -f hevc -y tests/RfbDesk.Windows.Tests/Data/strips444.h265
```
