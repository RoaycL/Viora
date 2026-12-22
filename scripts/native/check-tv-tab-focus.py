import io, os, re, time, subprocess as sp, xml.etree.ElementTree as ET
from PIL import Image
serial=os.environ['SERIAL']
def adb(*args,timeout=30):
    return sp.check_output(['adb','-s',serial,*args],timeout=timeout)
def nodes():
    adb('shell','uiautomator','dump','/data/local/tmp/viora-tab.xml')
    return ET.fromstring(adb('exec-out','cat','/data/local/tmp/viora-tab.xml'))
def focus(label):
    for _ in range(4):
        ns=[n for n in nodes().iter('node') if n.get('focused')=='true' and n.get('package')=='com.viora.nativeplayer.tv']
        if len(ns)==1 and ns[0].get('text')==label and ns[0].get('class')=='android.widget.Button':
            return [int(x) for x in re.findall(r'\d+',ns[0].get('bounds'))]
        time.sleep(.25)
    raise RuntimeError(('expected focused button',label,[(n.get('text'),n.get('class')) for n in ns]))
def key(k):
    adb('shell','input','keyevent',k)
def measure(b):
    a,t,c,d=b; w,h=c-a,d-t
    im=Image.open(io.BytesIO(adb('exec-out','screencap','-p'))).convert('RGB')
    assert 0<=a<c<=im.width and 0<=t<d<=im.height and w>=32 and h>=16,(b,im.size)
    # Keep outside the rounded corners and stock border; include the central text.
    roi=im.crop((a+w//5,t+h//5,c-w//5,d-h//5))
    px=list(roi.getdata()); n=len(px)
    return (round(sum(min(v)>=238 for v in px)/n,3),round(sum(max(v)<=40 for v in px)/n,3))
labels=['首页','资源库','收藏','观看记录','下载','设置','搜索']
pkg='com.viora.nativeplayer.tv'
def run(mode, hi=False):
    adb('shell','am','force-stop',pkg)
    adb('shell','am','start','-W','-n',pkg+'/.MainActivity')
    focus('选择本地视频')
    key('KEYCODE_DPAD_UP')
    for i,label in enumerate(labels):
        if i:key('KEYCODE_DPAD_RIGHT')
        b=focus(label); white,dark=measure(b)
        print(mode,'highContrast='+str(hi),label,'xyxy',b,'white/dark',white,dark,flush=True)
        if i<6:
            if mode=='baseline':assert white<.45,('unexpected baseline fill',label,white)
            else: assert white>.54 and dark>.012,('missing white surface or dark ink',label,white,dark)
    key('KEYCODE_DPAD_LEFT'); focus('设置')
    for lab in reversed(labels[:5]):
        key('KEYCODE_DPAD_LEFT');focus(lab)
    key('KEYCODE_DPAD_DOWN');focus('选择本地视频')
for mode in ['baseline','candidate']:
    if mode=='candidate':adb('uninstall',pkg)
    adb('install',os.path.join(os.environ['RUNNER_TEMP'],mode+'.apk'),timeout=120)
    run(mode)
adb('shell','settings','put','secure','high_text_contrast_enabled','1')
assert adb('shell','settings','get','secure','high_text_contrast_enabled').strip()==b'1'
run('candidate',True)
print('VIORA_TV_SECTION_FOCUS=passed image='+os.environ['VIORA_TV_IMAGE'],flush=True)
