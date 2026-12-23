// Owned loopback fixture only. C# 5 syntax so the same server drives a normal
// Windows desktop process from Windows PowerShell and the compiled transport tests.
using System;
using System.IO;
using System.Collections.Generic;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

public sealed class OwnedPublicInfoWire : IDisposable
{
    readonly TcpListener listener;
    readonly CancellationTokenSource closing = new CancellationTokenSource();
    readonly Task loop;
    readonly List<Task> active=new List<Task>();
    int count, errors, redirects;
    volatile string mode = "ok";
    public int Port { get; private set; }
    public int Requests { get { return Volatile.Read(ref count); } }
    public int Unexpected { get { return Volatile.Read(ref errors); } }
    public int Redirects { get { return Volatile.Read(ref redirects); } }
    public string Mode { set { mode = value; } }
    public OwnedPublicInfoWire()
    {
        listener = new TcpListener(IPAddress.Loopback,0);listener.Start();
        Port=((IPEndPoint)listener.LocalEndpoint).Port;loop=Run();
    }
    async Task Run()
    {
        try { while(!closing.IsCancellationRequested) { var peer=await listener.AcceptTcpClientAsync().ConfigureAwait(false); lock(active){active.RemoveAll(t=>t.IsCompleted);active.Add(Serve(peer,closing.Token));} } }
        catch(SocketException) { if(!closing.IsCancellationRequested) Interlocked.Increment(ref errors); }
        catch(ObjectDisposedException) { }
    }
    async Task Serve(TcpClient peer,CancellationToken stop)
    {
        try {
            using(peer)
            using(var net=peer.GetStream())
            using(var reader=new StreamReader(net,Encoding.ASCII,false,1024,true))
            {
                var request=await reader.ReadLineAsync().ConfigureAwait(false);
                if(request==null)return;
                bool jelly=request=="GET /jelly/System/Info/Public HTTP/1.1";
                bool emby=request=="GET /demo/emby/System/Info/Public HTTP/1.1";
                if(request=="GET /redirect-target HTTP/1.1") Interlocked.Increment(ref redirects);
                if(!jelly && !emby)Interlocked.Increment(ref errors);
                string field;
                for(int i=0; i<40 && !String.IsNullOrEmpty(field=await reader.ReadLineAsync().ConfigureAwait(false));i++)
                {
                    var colon=field.IndexOf(':');
                    if(colon<=0){Interlocked.Increment(ref errors);break;}
                    var key=field.Substring(0,colon).ToLowerInvariant();
                    if(key=="authorization"||key=="cookie"||key=="proxy-authorization"||
                       key=="x-emby-token"||key=="x-emby-authorization"||key=="traceparent"||
                       key=="content-length"||key=="transfer-encoding")Interlocked.Increment(ref errors);
                }
                var scenario=mode;
                Interlocked.Increment(ref count);
                if(scenario=="slow")await Task.Delay(8000,stop).ConfigureAwait(false);
                string status="200 OK",extra="",body="{\"ProductName\":\""+(jelly?"Jellyfin Server":"Emby Server")+"\",\"Id\":\"synthetic-id\"}";
                switch(scenario){
                    case "denied": status="401 Unauthorized";body="{}";break;
                    case "forbidden": status="403 Forbidden";body="{}";break;
                    case "redirect": status="302 Found";extra="Location: http://127.0.0.1:"+Port+"/redirect-target\r\n";body="";break;
                    case "bad":body="not json";break;
                    case "invalid-name":body="{123:\"ignored\"}";break;
                    case "escaped-name":body="{\"\\u0050roductName\":\"Emby Server\",\"I\\u0064\":\"owned-id\",\"\\u7535\\u5f71\":true}";break;
                    case "foreign":body="{\"ProductName\":\"Other\",\"Id\":\"synthetic-id\"}";break;
                    case "duplicate":body="{\"ProductName\":\"Emby Server\",\"Id\":\"a\",\"Id\":\"b\"}";break;
                    case "oversized":body=new string('x',32769);break;
                    case "unavailable":status="503 Unavailable";body="{}";break;
                }
                var data=Encoding.UTF8.GetBytes(body);
                var head=Encoding.ASCII.GetBytes("HTTP/1.1 "+status+"\r\nContent-Type: application/json\r\n"+extra+"Content-Length: "+data.Length+"\r\nConnection: close\r\n\r\n");
                await net.WriteAsync(head,0,head.Length,stop).ConfigureAwait(false);
                await net.WriteAsync(data,0,data.Length,stop).ConfigureAwait(false);
            }
        } catch(IOException){}catch(SocketException){}catch(OperationCanceledException){}catch(ObjectDisposedException){}
          catch(Exception){Interlocked.Increment(ref errors);}
    }
    public void Dispose()
    {
        closing.Cancel();listener.Stop();try{loop.Wait(1500);Task[] pending;lock(active){pending=active.ToArray();}Task.WaitAll(pending,1800);}catch(AggregateException){}closing.Dispose();
    }
}
