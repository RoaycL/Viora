using System;
using System.Collections.Generic;
using System.Drawing;
using System.IO;

public static class HistoryFrame
{
    [System.Runtime.InteropServices.DllImport("dwmapi.dll")]
    static extern int DwmFlush();
    // A real empty page is sparse. Prove its identity using actual, role-local caption ink
    // and graphics below instead of a homepage-specific whole-frame palette threshold.
    public static Bitmap Capture(IntPtr window,int pid,int w,int h)
    {
        if (DwmFlush()!=0) throw new InvalidOperationException("DWM did not flush");
        Point p=WindowsExactEmptyHome.VerifiedOrigin(window,pid,w,h);
        var im=new Bitmap(w,h,System.Drawing.Imaging.PixelFormat.Format24bppRgb);
        try {
            using (var g=Graphics.FromImage(im)) g.CopyFromScreen(p,Point.Empty,new Size(w,h),CopyPixelOperation.SourceCopy);
            if (p!=WindowsExactEmptyHome.VerifiedOrigin(window,pid,w,h))
                throw new InvalidOperationException("Owned History client moved during capture");
            return im;
        } catch { im.Dispose(); throw; }
    }

    static int Lum(Color a) { return (a.R+a.G+a.B)/3; }
    public static string Circle(string file, double[] expected)
    {
        using(var im=new Bitmap(file)) {
            double d=expected[2], cx=expected[0]+d/2, cy=expected[1]+d/2;
            int l=(int)Math.Floor(cx-d),t=(int)Math.Floor(cy-d),rr=(int)Math.Ceiling(cx+d),b=(int)Math.Ceiling(cy+d);
            if(l<=0||t<=0||rr>=im.Width||b>=im.Height||d<32)throw new InvalidOperationException("Invalid local comparison ROI");
            int w=rr-l+1,h=b-t+1;var mask=new bool[w*h];var seen=new bool[w*h];
            for(int y=0;y<h;y++){
                var left=im.GetPixel(l,t+y);var right=im.GetPixel(rr,t+y);
                for(int x=1;x<w-1;x++){var p=im.GetPixel(l+x,t+y);
                    double f=x/(double)(w-1);
                    // The disc is brighter than adjacent page backdrop along the same row.
                    mask[y*w+x]=Lum(p)-((1-f)*Lum(left)+f*Lum(right))>=7;
                }
            }
            int found=0,bx=0,by=0,bw=0,bh=0,fill=0,ink=0;
            for(int i=0;i<mask.Length;i++){
                if(!mask[i]||seen[i])continue;
                var q=new Queue<int>();q.Enqueue(i);seen[i]=true;
                int x0=w,y0=h,x1=-1,y1=-1,n=0;
                while(q.Count>0){
                    int a=q.Dequeue(),x=a%w,y=a/w;n++;
                    x0=Math.Min(x,x0);y0=Math.Min(y,y0);x1=Math.Max(x,x1);y1=Math.Max(y,y1);
                    for(int yy=Math.Max(0,y-1);yy<=Math.Min(h-1,y+1);yy++)for(int xx=Math.Max(0,x-1);xx<=Math.Min(w-1,x+1);xx++){
                        int k=yy*w+xx;if(!mask[k]||seen[k])continue;seen[k]=true;q.Enqueue(k);
                    }
                }
                int ww=x1-x0+1,hh=y1-y0+1;double occupancy=n/(double)(ww*hh);
                if(ww<d*.82||hh<d*.82||ww>d*1.18||hh>d*1.18||occupancy<.65||occupancy>.9)continue;
                if(Math.Abs(l+x0+ww*.5-cx)>d*.2||Math.Abs(t+y0+hh*.5-cy)>d*.45)continue;
                found++;bx=l+x0;by=t+y0;bw=ww;bh=hh;fill=n;
                int row=by+bh/3;int disc=Lum(im.GetPixel(bx+bw/5,row));ink=0;
                for(int yy=by+bh/5;yy<by+4*bh/5;yy++)for(int xx=bx+bw/5;xx<bx+4*bw/5;xx++)if(Lum(im.GetPixel(xx,yy))>=disc+50)ink++;
            }
            return String.Join(",",new int[]{found,bx,by,bw,bh,fill,ink});
        }
    }
    public static string TextInk(string file,double[] r)
    {
        using(var im=new Bitmap(file)){
            int l=Math.Max(0,(int)Math.Floor(r[0])-1),t=Math.Max(0,(int)Math.Floor(r[1])-1);
            int end=Math.Min(im.Width,(int)Math.Ceiling(r[0]+r[2])+1),bot=Math.Min(im.Height,(int)Math.Ceiling(r[1]+r[3])+1);
            int lx=end,ty=bot,rx=-1,by=-1,n=0;
            for(int y=t;y<bot;y++)for(int x=l;x<end;x++){
                var p=im.GetPixel(x,y);if(Math.Min(p.R,Math.Min(p.G,p.B))<186)continue;
                lx=Math.Min(lx,x);ty=Math.Min(ty,y);rx=Math.Max(rx,x);by=Math.Max(by,y);n++;
            }
            return String.Join(",",new int[]{n,lx,ty,rx,by});
        }
    }
}
