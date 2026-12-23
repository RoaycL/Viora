#define _POSIX_C_SOURCE 200809L
#include <stdint.h>
#include <stdio.h>
#include <stdlib.h>
#include <string.h>
#include <time.h>
#include <dlfcn.h>

typedef int32_t (*pick_fn)(int32_t,const uint8_t *,uint32_t);
static uint64_t now_ns(void) {
    struct timespec t;
    if (clock_gettime(CLOCK_MONOTONIC, &t)) abort();
    return (uint64_t)t.tv_sec*1000000000u+(uint64_t)t.tv_nsec;
}
static unsigned field(uint8_t *p,const char *s) {
    unsigned n=(unsigned)strlen(s);
    if(n>256) abort();
    p[0]=(uint8_t)n; p[1]=(uint8_t)(n>>8); memcpy(p+2,s,n);
    return n+2;
}
static int cmp(const void *a,const void *b) {
    double x=*(const double *)a, y=*(const double *)b;
    return (x>y)-(x<y);
}
static double measure(pick_fn f,const uint8_t *buf,unsigned len,unsigned loops,int expect) {
    unsigned sum=0; uint64_t st=now_ns();
    for (unsigned i=0;i<loops;++i) sum+=(unsigned)f(3,buf,len);
    uint64_t dt=now_ns()-st;
    if(sum!=loops*(unsigned)expect) abort();
    return (double)dt/loops;
}
static void check(unsigned n,int mode,unsigned label_len,pick_fn old,pick_fn newfn) {
    uint8_t buf[65537]; char label[251]; unsigned len=2,tail=0;
    if(n<1||n>128||label_len>=sizeof label) abort();
    memset(label,'x',label_len); label[label_len]=0;
    buf[0]=(uint8_t)n;buf[1]=0;
    /* first: immediate embedded best. last: first external best, last embedded.
       none: not an English track. No externally supplied media or credentials. */
    for(unsigned i=0;i<n;++i) {
        int en=(mode==0&&i==0)||(mode==1&&(i==0||i+1==n));
        int ext=mode==1&&i==0&&i+1<n;
        tail=len;buf[len++]=(uint8_t)ext;
        len+=field(buf+len,en?"en":"jpn");len+=field(buf+len,en?"English":label);
    }
    int expect=mode==0?2:mode==1?(int)n+1:0;
    if(len>65536 || old(3,buf,len)!=expect||newfn(3,buf,len)!=expect) abort();
    unsigned loops= n<=8?20000: n<=32?3000:1000;
    double x[21],y[21];
    (void)measure(old,buf,len,100,expect);(void)measure(newfn,buf,len,100,expect);
    for(int i=0;i<21;++i) {
        if(i%2==0){ x[i]=measure(old,buf,len,loops,expect);y[i]=measure(newfn,buf,len,loops,expect); }
        else { y[i]=measure(newfn,buf,len,loops,expect);x[i]=measure(old,buf,len,loops,expect); }
    }
    qsort(x,21,sizeof(*x),cmp);qsort(y,21,sizeof(*y),cmp);
    printf("BENCH n=%u placement=%s label=%u bytes=%u loops=%u rounds=21 old_ns_p50=%.1f old_ns_p95=%.1f new_ns_p50=%.1f new_ns_p95=%.1f median_ratio=%.3f\n",
        n,mode==0?"first":mode==1?"last":"absent",label_len,len,loops,x[10],x[19],y[10],y[19],x[10]/y[10]);
    if(mode==0&&n==128){
        uint8_t save=buf[tail];buf[tail]=2;
        if(old(3,buf,len)!=-1||newfn(3,buf,len)!=-1)abort();
        buf[tail]=save;save=buf[len-1];buf[len-1]=0xff;
        if(old(3,buf,len)!=-1||newfn(3,buf,len)!=-1)abort();
        buf[len-1]=save;
        if(old(3,buf,len-1)!=-1||newfn(3,buf,len-1)!=-1)abort();
        buf[len]=0;if(old(3,buf,len+1)!=-1||newfn(3,buf,len+1)!=-1)abort();
    }
}
int main(int argc,char **argv) {
    if(argc!=3) return 1;
    void *a=dlopen(argv[1],RTLD_NOW|RTLD_LOCAL),*b=dlopen(argv[2],RTLD_NOW|RTLD_LOCAL);
    if(!a||!b){fprintf(stderr,"library load: %s\n",dlerror());return 2;}
    pick_fn old=(pick_fn)dlsym(a,"viora_pick_subtitle_v1"),newfn=(pick_fn)dlsym(b,"viora_pick_subtitle_v1");
    if(!old||!newfn||old==newfn) return 3;
    unsigned n[]={1,8,32,128};
    for(unsigned i=0;i<4;++i)for(int j=0;j<3;++j)check(n[i],j,24,old,newfn);
    check(128,0,250,old,newfn);
    puts("PASS subtitle ABI correctness, late-validation and isolated timing cases");
    return 0;
}
