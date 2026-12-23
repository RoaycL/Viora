using System;
using System.ComponentModel;
using System.Runtime.InteropServices;
using System.Threading;
using System.Drawing;

public static class ShellMinimumProbe
{
    [StructLayout(LayoutKind.Sequential)] struct R { public int L,T,Ri,B; }
    [StructLayout(LayoutKind.Sequential)] struct P { public int X,Y; public P(int x,int y){X=x;Y=y;} }
    [StructLayout(LayoutKind.Sequential)] struct M { public int X,Y; public uint Data,Flags,Time; public UIntPtr Extra; }
    [StructLayout(LayoutKind.Sequential)] struct Input { public uint Type; public M Mouse; }
    [DllImport("user32")] static extern bool GetWindowRect(IntPtr h,out R r);
    [DllImport("user32")] static extern bool GetClientRect(IntPtr h,out R r);
    [DllImport("user32")] static extern bool ClientToScreen(IntPtr h,ref P p);
    [DllImport("dwmapi")] static extern int DwmGetWindowAttribute(IntPtr h,int which,out R r,int sz);
    [DllImport("user32")] static extern uint GetDpiForWindow(IntPtr h);
    [DllImport("user32")] static extern bool SetWindowPos(IntPtr h,IntPtr q,int x,int y,int w,int hgt,uint flags);
    [DllImport("user32")] static extern IntPtr WindowFromPoint(P p);
    [DllImport("user32")] static extern IntPtr GetAncestor(IntPtr h,uint flags);
    [DllImport("user32",CharSet=CharSet.Unicode)] static extern IntPtr SendMessageTimeout(IntPtr h,uint msg,IntPtr wp,IntPtr lp,uint flags,uint timeout,out UIntPtr result);
    [DllImport("user32")] static extern int GetSystemMetrics(int metric);
    [DllImport("user32")] static extern short GetAsyncKeyState(int key);
    [DllImport("user32")] static extern bool GetCursorPos(out P p);
    [DllImport("user32")] static extern bool IsZoomed(IntPtr h);
    [DllImport("user32",SetLastError=true)] static extern uint SendInput(uint count,Input[] data,int size);
    [DllImport("user32",EntryPoint="SystemParametersInfoW",ExactSpelling=true)] static extern bool Sys(uint action,uint param,out R area,uint flags);
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct Mode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Device;
        public ushort Spec, Driver, Size, Extra;
        public uint Fields;
        public int PositionX, PositionY;
        public uint Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string Form;
        public ushort LogPixels;
        public uint BitsPerPel, Width, Height, Flags, Hertz, IcmMethod, IcmIntent, MediaType, DitherType,
            Reserved1, Reserved2, PanningWidth, PanningHeight;
    }

    [DllImport("user32", EntryPoint = "EnumDisplaySettingsW", CharSet = CharSet.Unicode, ExactSpelling = true)]
    private static extern bool EnumMode(string name, int number, ref Mode mode);
    [DllImport("user32", EntryPoint = "ChangeDisplaySettingsW", ExactSpelling = true)]
    private static extern int ChangeMode(ref Mode mode, uint flags);

    static void Need(bool b,string s){if(!b)throw new InvalidOperationException(s);}
    static void Owned(IntPtr h,int pid){Need(h!=IntPtr.Zero&&WindowsReleaseDesktop.Owns(h,pid)&&WindowsReleaseDesktop.InputDesktopReady(),"Not the isolated app on the input desktop");}
    static void Fore(IntPtr h,int pid){Owned(h,pid);Need(WindowsReleaseDesktop.GetForegroundWindow()==h,"Window lost foreground");}
    public static int Dpi(IntPtr h,int pid){Owned(h,pid);return checked((int)GetDpiForWindow(h));}
    static Rectangle Rect(R r){return Rectangle.FromLTRB(r.L,r.T,r.Ri,r.B);}
    public static Rectangle Outer(IntPtr h,int pid){Owned(h,pid);R r;Need(GetWindowRect(h,out r),"No outer rect");return Rect(r);}
    public static Rectangle Work(){R r;Need(Sys(0x30,0,out r,0),"No primary work area");return Rect(r);}
    public static string Geometry(IntPtr h,int pid){
        var outer=Outer(h,pid); R r,d;Need(GetClientRect(h,out r),"No client");var p=new P(0,0);Need(ClientToScreen(h,ref p),"No client origin");
        int e=DwmGetWindowAttribute(h,9,out d,Marshal.SizeOf(typeof(R)));Need(e==0,"DWM frame unavailable");
        return "outer="+outer+" client="+new Rectangle(p.X,p.Y,r.Ri-r.L,r.B-r.T)+" visibleDWM="+Rect(d)+" dpi="+Dpi(h,pid);
    }
    public static void Position(IntPtr h,int pid,int width,int height){
        Fore(h,pid);var a=Work();Need(a.Width>=width+64&&a.Height>=height+64&&!IsZoomed(h),"Insufficient desktop for precondition");
        Need(SetWindowPos(h,IntPtr.Zero,a.Left+32,a.Top+32,width,height,0x14),"Could not prepare restored witness");}
    static bool At(IntPtr h,int hit,P p){
        var lp=new IntPtr((p.X&65535)|((p.Y&65535)<<16));UIntPtr result;
        return GetAncestor(WindowFromPoint(p),2)==h&&SendMessageTimeout(h,0x84,IntPtr.Zero,lp,2,500,out result)!=IntPtr.Zero&&result.ToUInt32()==(uint)hit;
    }
    static P Edge(IntPtr h,Rectangle a,int hit){
        for(int i=0;i<16;i++)for(int j=0;j<16;j++){
            var p=new P(hit==15?a.Left+a.Width/2:a.Right-1-i,hit==11?a.Top+a.Height/2:a.Bottom-1-j);
            if(At(h,hit,p))return p;
        }
        throw new InvalidOperationException("No owned, hittable non-client HT="+hit+" at "+a);
    }
    static void Mouse(uint flags,int x,int y){
        Need(Marshal.SizeOf(typeof(Input))==40,"Unexpected x64 MOUSEINPUT");
        var m=new M{Flags=flags};
        if((flags&1)!=0){
            int l=GetSystemMetrics(76),t=GetSystemMetrics(77),w=GetSystemMetrics(78),h=GetSystemMetrics(79);
            Need(x>=l&&x<l+w&&y>=t&&y<t+h,"Outside physical desktop");
            m.X=(int)(((long)(x-l)*65536+32768)/w);m.Y=(int)(((long)(y-t)*65536+32768)/h);m.Flags|=0xC000;
        }
        Need(SendInput(1,new[]{new Input{Mouse=m}},40)==1,"Physical input not delivered");
    }
    public static Rectangle Drag(IntPtr h,int pid,int hit,int width,int height){
        Fore(h,pid);Need(!IsZoomed(h)&&GetAsyncKeyState(1)>=0,"Unexpected initial mouse or Shell state");
        var a=Outer(h,pid);var start=Edge(h,a,hit);
        int dx=hit==15?0:width-a.Width,dy=hit==11?0:height-a.Height;
        Mouse(1,start.X,start.Y);Thread.Sleep(90);P q;Need(GetCursorPos(out q)&&q.X==start.X&&q.Y==start.Y&&At(h,hit,q),"Wrong cursor or ownership before press");
        Console.WriteLine("DRAG_BEFORE ht="+hit+" point="+q.X+","+q.Y+" delta="+dx+","+dy+" "+Geometry(h,pid));
        Fore(h,pid);Mouse(2,0,0);try{
            Thread.Sleep(90);Need(GetAsyncKeyState(1)<0,"No actual button-down");
            for(int i=1;i<=16;i++){
                Fore(h,pid);Mouse(1,start.X+dx*i/16,start.Y+dy*i/16);Thread.Sleep(24);
            }
        }finally{Mouse(4,0,0);}
        Thread.Sleep(180);Fore(h,pid);Need(GetAsyncKeyState(1)>=0,"Button still down");var b=Outer(h,pid);Thread.Sleep(130);
        Need(Outer(h,pid)==b,"Unstable result");
        Need(b.Left==a.Left&&b.Top==a.Top&&(hit!=11||b.Height==a.Height)&&(hit!=15||b.Width==a.Width),"Wrong axes or anchor");
        Console.WriteLine("DRAG_AFTER ht="+hit+" "+Geometry(h,pid));return b;
    }
    public static void MaxRestore(IntPtr h,int pid){
        Fore(h,pid);var r=Outer(h,pid);WindowsReleaseDesktop.ShowWindow(h,3);Thread.Sleep(300);Need(IsZoomed(h),"Maximize failed");
        WindowsReleaseDesktop.ShowWindow(h,9);Thread.Sleep(300);Need(!IsZoomed(h)&&Outer(h,pid)==r,"Restore did not preserve outer rect");
    }
    // Only on this disposable hosted primary desktop, choose an advertised mode
    // smaller than the normal Shell minimum. No registry changes, no driver installation.
    public sealed class Small : IDisposable {
        Mode before;bool touched;
        static Mode New(){Need(Marshal.SizeOf(typeof(Mode))==220,"Unknown DEVMODE");return new Mode{Size=220,Device="",Form=""};}
        public Small(){
            before=New();Need(EnumMode(null,-1,ref before),"Cannot query primary mode");
            try{
                for(int i=0;i<256;i++){
                    var m=New();if(!EnumMode(null,i,ref m))break;
                    if(m.Width!=800||m.Height!=600||m.Orientation!=before.Orientation||m.BitsPerPel!=before.BitsPerPel)continue;
                    if(ChangeMode(ref m,2)!=0||ChangeMode(ref m,0)!=0)continue;
                    touched=true;Thread.Sleep(800);var a=Work();Need(a.Width<=800&&a.Height<=600&&a.Width>0&&a.Height>0,"Tiny mode not applied");return;
                }
                throw new InvalidOperationException("No advertised temporary 800x600 mode; small workspace unproven.");
            }catch{Dispose();throw;}
        }
        public void Dispose(){if(touched){var m=before;Need(ChangeMode(ref m,0)==0,"Could not restore disposable display");touched=false;Thread.Sleep(600);var now=New();Need(EnumMode(null,-1,ref now)&&now.Width==m.Width&&now.Height==m.Height,"Disposable display not restored");}}
    }
}
