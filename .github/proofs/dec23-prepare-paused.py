import sys,pathlib,subprocess
base='f6ef30dec368d7bb222b951e5328e201b1acd039'
kind=sys.argv[1]; work=pathlib.Path(sys.argv[2]).resolve(); root=pathlib.Path.cwd()
if kind not in ('baseline','candidate','plain'): raise SystemExit('bad role')
def one(s,a,b):
    if s.count(a)!=1: raise ValueError('changed anchor '+a[:100])
    return s.replace(a,b)
def git(*args): return subprocess.check_output(['git','-C',str(work),*args],text=True).strip()
want=base if kind=='baseline' else subprocess.check_output(['git','rev-parse','HEAD'],text=True).strip()
assert git('rev-parse','HEAD')==want and git('status','--porcelain')=='','source not pristine'
# The uninstrumented payload is exactly the candidate; diagnostic patches never enter product source.
if kind!='plain':
    wd=work/'native/windows'
    for fn in ['PlayerWindow.Bottom.cs','PlayerWindow.Chrome.cs','PlayerWindow.xaml.cs']:
        p=wd/fn;s=p.read_text(encoding='utf-8-sig')
        if fn=='PlayerWindow.Bottom.cs':
            if kind=='baseline': s=one(s,'_bottomRefresh.Tick += (_, _) => RefreshBottomChrome();','_bottomRefresh.Tick += (_, _) => { PauseProof.Hit(0); RefreshBottomChrome(); };')
            else: s=one(s,'_bottomRefresh.Tick += (_, _) =>\n        {','_bottomRefresh.Tick += (_, _) =>\n        {\n            PauseProof.Hit(0);')
            s=one(s,'var session = player.PlaybackSession;\n            long duration = Math.Max','PauseProof.Hit(1);\n            var session = player.PlaybackSession;\n            long duration = Math.Max')
        if fn=='PlayerWindow.Chrome.cs':s=one(s,'_chromeTimer.Tick += (_, _) => HideChromeWhenPlaying();','_chromeTimer.Tick += (_, _) => { PauseProof.Hit(4); HideChromeWhenPlaying(); };')
        if fn=='PlayerWindow.xaml.cs':
            s=one(s,'if (_closed || state.Closed || state != _progress) return;','PauseProof.Hit(5);\n            if (_closed || state.Closed || state != _progress) return;')
            if kind=='candidate':
                s=one(s,'void OnPauseProperty(object sender, object args)\n        {','void OnPauseProperty(object sender, object args)\n        {\n            PauseProof.Hit(2);')
                s=one(s,'System.Threading.Interlocked.Exchange(ref observationQueued, 0);\n                if (!observePause','System.Threading.Interlocked.Exchange(ref observationQueued, 0);\n                PauseProof.Hit(3);\n                if (!observePause')
        p.write_text(s,encoding='utf-8')
    (wd/'PauseProof.cs').write_text('''using System;
using System.IO.MemoryMappedFiles;
namespace Viora.WinUI;
internal static class PauseProof {
    static readonly MemoryMappedFile Map=MemoryMappedFile.CreateNew(@"Local\\VioraPauseOverlay-"+Environment.ProcessId, 64, MemoryMappedFileAccess.ReadWrite);
    static readonly MemoryMappedViewAccessor A=Map.CreateViewAccessor(0,64,MemoryMappedFileAccess.ReadWrite);
    static readonly object Gate=new();
    static readonly long[] Counts=new long[6];
    internal static void Hit(int n) { lock(Gate) A.Write(n*8,++Counts[n]); }
}''',encoding='utf-8')

# Adapt prior passing owned wheel harness, not product input, then use its exact UI/owner/fixture checks unchanged.
p=root/'.github/proofs/wheel-template/.github/proofs/VerifyPictureDouble.ps1'
ptext=p.read_text(encoding='utf-8-sig')
ptext=one(ptext,'refs/heads/native/proof-player-picture-double-a066e2c','refs/heads/proof/dec23-paused-bottom-observation')
i=ptext.index("if ($env:CLOCK_ROLE");j=ptext.index('$directory=',i)
ptext=ptext[:i]+"""if ((git -C $checkout rev-parse HEAD).Trim() -cne $env:CLOCK_SHA -or $env:PAUSE_KIND -cnotin @('baseline','candidate','plain')){throw 'Detached SHA or proof mode changed.'}
"""+ptext[j:]
ptext=one(ptext,"$role=$env:CLOCK_ROLE","$role='candidate' # Both sides already implement the picture wheel.")
g=(root/'.github/proofs/pause-sequence.ps1').read_text(encoding='utf-8-sig')
ptext=one(ptext,"        SetLevel 50\n        DecodedWheel 120;ExpectLevel",g+"\n        SetLevel 50\n        DecodedWheel 120;ExpectLevel")
extra=(root/'.github/proofs/pause-extra.cs.txt').read_text(encoding='utf-8-sig')
ptext=one(ptext,'    public static int[] PictureGeometry(',extra+'\n    public static int[] PictureGeometry(')
post=(root/'.github/proofs/pause-post.ps1').read_text(encoding='utf-8-sig')
ptext=one(ptext,"        Write-Output 'viora_owned_wheel_observed=passed'",post+"\n        Write-Output 'viora_owned_wheel_observed=passed'")
rpost=(root/'.github/proofs/pause-reopen.ps1').read_text(encoding='utf-8-sig')
ptext=one(ptext,"$utf8Bom=[Text.UTF8Encoding]::new($true)","$reopen=@'\n"+rpost+"\n'@\n$closeShell='        Close-NativeShell ''Library shell'' $launchAge'\n$src=Replace-Once $src $closeShell ($reopen+[Environment]::NewLine+$closeShell)\n$utf8Bom=[Text.UTF8Encoding]::new($true)")
# product test sources have fresh directories specific to each scenario/run
ptext=one(ptext,"'viora_owned_wheel_observed=passed'))","'viora_owned_wheel_observed=passed','viora_pause_gate=passed','viora_pause_reopen=passed'))")
ptext=one(ptext,"Join-Path $PSScriptRoot 'ordinary-candidate'","Join-Path $PSScriptRoot ('ordinary-'+$env:PAUSE_KIND)")
ptext=one(ptext,"$smoke=@(& powershell.exe -NoProfile -NonInteractive -Sta -File $target -ExpectedStageTree $ExpectedStageTree 2>&1)","$savedErr=$ErrorActionPreference\n        try {\n            $ErrorActionPreference='Continue'; $PSNativeCommandUseErrorActionPreference=$false\n            $smoke=@(& powershell.exe -NoProfile -NonInteractive -Sta -File $target -ExpectedStageTree $ExpectedStageTree 2>&1 | ForEach-Object { Write-Host $_; $_ })\n            $childExit=$LASTEXITCODE\n        } finally { $ErrorActionPreference=$savedErr }\n        $LASTEXITCODE=$childExit")
ptext=one(ptext,"$smoke | Write-Output","# Already streamed every observed line, including failures.")
pout=root/'.github/proofs/VerifyPause.ps1';pout.write_text(ptext,encoding='utf-8-sig')
