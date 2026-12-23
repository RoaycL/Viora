using System;
using System.Runtime.InteropServices;
using System.Threading;

public static partial class WindowsReleaseDesktop {
  public static bool RailCursor(int x,int y){Point p;return GetCursorPos(out p)&&p.X==x&&p.Y==y;}
  private static bool InOwnedClient(IntPtr shell,int pid,int x,int y){
    Point p=new Point{X=x,Y=y};return Owns(shell,pid)&&InputDesktopReady()&&GetAncestor(WindowFromPoint(p),2)==shell;
  }
  public static void RailKey(IntPtr h,int pid,ushort vk){
    if((Title(h)!="Viora"&&Title(h)!="Viora · 原生预览") || !OwnsLibraryKeyboard(h,pid) ||
       !(vk==13||vk==27||vk==37||vk==38||vk==39||vk==40))throw new InvalidOperationException("Not an owned rail key");
    SendKey(h,pid,IntPtr.Zero,vk);
  }
  private static void Mouse(uint flags,int x,int y){
    int left=GetSystemMetrics(76),top=GetSystemMetrics(77),w=GetSystemMetrics(78),h=GetSystemMetrics(79);
    if(w<1||h<1||x<left||x>=left+w||y<top||y>=top+h||IntPtr.Size!=8||Marshal.SizeOf(typeof(Input))!=40)
      throw new InvalidOperationException("Invalid pointer point/ABI");
    var m=new MouseData {Flags=flags};
    if((flags&1)!=0){m.X=(int)(((long)(x-left)*65536+w/2)/w);m.Y=(int)(((long)(y-top)*65536+h/2)/h);}
    if(SendInput(1,new[]{new Input{Data=new InputData{Mouse=m}}},40)!=1)throw new InvalidOperationException("Single pointer input not delivered");
  }
  public static void RailMove(IntPtr shell,int pid,int x,int y,IntPtr foreground,bool left){
    if((Title(shell)!="Viora"&&Title(shell)!="Viora · 原生预览") || !InOwnedClient(shell,pid,x,y) || GetForegroundWindow()!=foreground ||
       (foreground!=shell && (!Owns(foreground,System.Diagnostics.Process.GetCurrentProcess().Id)||Title(foreground)!="Viora hosted foreground witness")) ||
       (GetAsyncKeyState(1)<0)!=left || GetAsyncKeyState(2)<0 || GetAsyncKeyState(4)<0)
      throw new InvalidOperationException("Unexpected foreground, target, modifier or pointer ownership");
    Mouse(0x8000|0x4000|0x2000|1,x,y);Thread.Sleep(70);
    if(!RailCursor(x,y)||!InOwnedClient(shell,pid,x,y)||GetForegroundWindow()!=foreground)
      throw new InvalidOperationException("Point/foreground changed after move");
  }
  public static void RailButton(IntPtr shell,int pid,int x,int y,bool down){
    if(Title(shell)!="Viora · 原生预览"||!OwnsLibraryPoint(shell,pid,x,y)||!RailCursor(x,y)||(GetAsyncKeyState(1)<0)==down)
      throw new InvalidOperationException("Not an owned drag segment");
    Mouse(down?2u:4u,x,y);
  }
  public static void EndHeld(IntPtr shell,int pid){
    Point p;if(GetAsyncKeyState(1)<0 && Owns(shell,pid)&&GetForegroundWindow()==shell&&GetCursorPos(out p)&&InOwnedClient(shell,pid,p.X,p.Y))Mouse(4,p.X,p.Y);
  }
}