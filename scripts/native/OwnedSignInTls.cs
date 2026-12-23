#!/usr/bin/env dotnet
#:property PublishAot=false
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;

if(!OperatingSystem.IsWindows() || Environment.GetEnvironmentVariable("RUNNER_ENVIRONMENT")!="github-hosted" ||
    args.Length!=1 || Path.GetFullPath(args[0])!=Path.Combine(Environment.GetEnvironmentVariable("RUNNER_TEMP")!,"viora-login-ui-wire"))
    throw new InvalidOperationException("Disposable hosted fixture only.");
string root=args[0];
using var key=ECDsa.Create(ECCurve.NamedCurves.nistP256);
var request=new CertificateRequest("CN=Viora owned UI fixture",key,HashAlgorithmName.SHA256);
var sans=new SubjectAlternativeNameBuilder();sans.AddIpAddress(IPAddress.Loopback);request.CertificateExtensions.Add(sans.Build());
using var generated=request.CreateSelfSigned(DateTimeOffset.UtcNow.AddMinutes(-5),DateTimeOffset.UtcNow.AddHours(1));
using var leaf=X509CertificateLoader.LoadPkcs12(generated.Export(X509ContentType.Pkcs12),null,X509KeyStorageFlags.UserKeySet);
using var server=new TcpListener(IPAddress.Loopback,0);server.Start();
File.WriteAllText(Path.Combine(root,"port.tmp"),((IPEndPoint)server.LocalEndpoint).Port.ToString());
File.Move(Path.Combine(root,"port.tmp"),Path.Combine(root,"port"));
using var stopping=new CancellationTokenSource(TimeSpan.FromMinutes(6));int count=0;
var clients=new List<Task>();
while(!File.Exists(Path.Combine(root,"stop")) && !stopping.IsCancellationRequested) {
    if(!server.Pending()){await Task.Delay(35);continue;}
    var peer=await server.AcceptTcpClientAsync(stopping.Token);
    string mode=File.ReadAllText(Path.Combine(root,"mode"));
    int n=++count;
    clients.Add(Task.Run(async()=>{
        using(peer)
        using(var tls=new SslStream(peer.GetStream(),false)) {
            try {
                File.WriteAllText(Path.Combine(root,"request-"+n),mode);
                if(mode=="wait"){await Task.Delay(11000,stopping.Token);return;}
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions{ServerCertificate=leaf},stopping.Token);
                // A platform accepting the untrusted leaf must not be counted as a passing proof.
                var single=new byte[1];
                if(await tls.ReadAsync(single,stopping.Token)>0)File.WriteAllText(Path.Combine(root,"unexpected-http"),"1");
            } catch(Exception e) when(e is AuthenticationException or IOException or OperationCanceledException) { }
        }
    }));
}
stopping.Cancel();await Task.WhenAll(clients);
