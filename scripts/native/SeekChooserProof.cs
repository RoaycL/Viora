using System;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

public static partial class WindowsReleaseDesktop
{
    public static void SeekProofKey(IntPtr shell,int pid,ushort vk)
    {
        var title=Title(shell);var active=GetForegroundWindow();
        if((title!="Viora · 原生预览" && title!="Viora") || !Owns(shell,pid) ||
            !Owns(active,pid) || (active!=shell && GetAncestor(active,3)!=shell) ||
            !(vk==0x0d||vk==0x1b||vk==0x26||vk==0x28||vk==0x27||vk==0x09))
            throw new InvalidOperationException("Not a scoped ordinary shell/menu keyboard action");
        SendKey(active,pid,IntPtr.Zero,vk);
    }
    public static void SeekProofWheel(IntPtr shell,int pid,int x,int y,int delta)
    {
        Point p;
        if(Title(shell)!="Viora" || !OwnsLibraryPoint(shell,pid,x,y) ||
            !GetCursorPos(out p) || p.X!=x||p.Y!=y || Math.Abs(delta)!=120)
            throw new InvalidOperationException("Not the owned Flutter right-hand scroll region");
        if(GetAsyncKeyState(1)<0||GetAsyncKeyState(0x11)<0||GetAsyncKeyState(0x12)<0)
            throw new InvalidOperationException("Unexpected held modifier/button");
        var inputs=new[]{new Input {Data=new InputData { Mouse=new MouseData {Flags=0x0800,Data=unchecked((uint)delta)}}}};
        if(SendInput(1,inputs,Marshal.SizeOf(typeof(Input)))!=1)throw new InvalidOperationException("Wheel not delivered");
    }
}

public sealed class SeekTransactions : IDisposable
{
    readonly FileSystemWatcher watcher;
    int attempts, overflows;
    public SeekTransactions(string directory)
    {
        if(!Directory.Exists(directory))throw new IOException("No isolated preview root");
        watcher=new FileSystemWatcher(directory,"seek-step-v1.*.tmp");
        watcher.NotifyFilter=NotifyFilters.FileName;
        watcher.Created+=(s,e)=>Interlocked.Increment(ref attempts);
        watcher.Error+=(s,e)=>Interlocked.Increment(ref overflows);
        watcher.EnableRaisingEvents=true;
    }
    // In this pinned backend one CREATE of the unique .tmp file is one attempted transaction.
    public int Count { get{if(Volatile.Read(ref overflows)!=0)throw new IOException("Watcher overflow");return Volatile.Read(ref attempts);}}
    public void Dispose(){watcher.Dispose();}
}
