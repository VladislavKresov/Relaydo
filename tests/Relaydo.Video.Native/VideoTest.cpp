// Hardware smoke test for scripts/Test-Video.ps1. The test DLL only accepts generated textures.
// Each capture call drains a previously submitted frame. Its duration measures
// elapsed time inside the asynchronous API. End-to-end viewer latency is separate.
#define NOMINMAX
#include <windows.h>
#include <timeapi.h>
#include <algorithm>
#include <chrono>
#include <cstdio>
#include <cstdlib>
#include <thread>
#include <vector>

struct Codec;
extern "C" __declspec(dllimport) HRESULT video_open(UINT,UINT,int,Codec**);
extern "C" __declspec(dllimport) int video_capture(Codec*,BYTE*,DWORD);
extern "C" __declspec(dllimport) int video_process(Codec*,const BYTE*,DWORD,BYTE*,DWORD);
extern "C" __declspec(dllimport) void video_configure(Codec*,UINT,int);
extern "C" __declspec(dllimport) UINT video_test_rate(Codec*);
extern "C" __declspec(dllimport) void video_test_row(BYTE*,const BYTE*,const BYTE*,UINT);
extern "C" __declspec(dllimport) void video_close(Codec*);

using Clock = std::chrono::steady_clock;
using Seconds = std::chrono::duration<double>;
static double ms(Clock::duration d) { return Seconds(d).count()*1000; }

static void waitUntil(Clock::time_point deadline) {
    auto remaining = deadline - Clock::now();
    if (ms(remaining) > 2) std::this_thread::sleep_for(remaining - std::chrono::milliseconds(2));
    while (Clock::now() < deadline) YieldProcessor();
}

static void timings(const char* label, std::vector<double>& values) {
    if (values.empty()) return;
    std::sort(values.begin(),values.end());
    printf("  %s p50 %.3f ms, p95 %.3f ms\n", label,
           values[values.size()/2],values[(95*values.size()-1)/100]);
}

static bool checkRows() {
    // At width 262 the first 256 positions visit every Y. Vary both chroma
    // bytes across their full range at each pixel and exercise the scalar tail.
    for (int width : {2,4,6,8,16,18,262,934,1918,1920}) {
        std::vector<BYTE> y(width+1), uv(width+1), pixels(width*4+2,0xaa);
        for (int x=0; x<width; ++x) y[1+x] = BYTE(x);
        int range = width==262 ? 256 : 8;
        for (int u=0; u<range; ++u) for (int v=0; v<range; ++v) {
            for (int x=0; x<width; x+=2) {
                uv[1+x] = BYTE(u+x/2);
                uv[2+x] = BYTE(v+7*x/2);
            }
            video_test_row(pixels.data()+1,y.data()+1,uv.data()+1,width);
            if (pixels.front()!=0xaa || pixels.back()!=0xaa) return false;
            for (int x=0; x<width; ++x) {
                int c=298*(y[1+x]-16)+128, d=uv[1+(x&~1)]-128, e=uv[2+(x&~1)]-128;
                int expected[] = {(c+516*d)>>8,(c-100*d-208*e)>>8,(c+409*e)>>8,255};
                for (int i=0; i<4; ++i) {
                    if (pixels[1+4*x+i] != std::clamp(expected[i],0,255)) {
                        printf("NV12 mismatch at width %d, x %d, component %d, YUV %d/%d/%d\n",
                               width,x,i,y[1+x],d+128,e+128);
                        return false;
                    }
                }
            }
        }
    }
    printf("NV12 matches scalar BT.601 for all 16777216 YUV triples and unaligned row tails.\n");
    return true;
}

enum Cursor { White, Clipped, Mono, Masked };

static bool matchesPointer(Cursor mode, const BYTE* pixel, const BYTE* background) {
    if (pixel[3] != 255) return false;
    for (int i=0; i<3; ++i) {
        int expected = mode==Mono || mode==Masked ? 255-background[i] : 255;
        if (std::abs(int(pixel[i])-expected) > 25) return false;
    }
    return true;
}

static int run(bool large, bool still, Cursor mode = White, bool idle = true) {
    wchar_t kind[] = {wchar_t(L'0'+mode),0};
    SetEnvironmentVariableW(L"RELAYDO_TEST_CURSOR",kind);
    SetEnvironmentVariableW(L"RELAYDO_TEST_LARGE",large ? L"1" : L"0");
    SetEnvironmentVariableW(L"RELAYDO_TEST_STATIC",still ? L"1" : L"0");
    constexpr int w=1920, h=1080;
    std::vector<BYTE> packet(512*1024), pixels(w*h*4);
    constexpr const char* cursors[] = {"white","clipped","mono","masked"};
    printf("%s -> 1920x1080, %s, %s cursor\n", large ? "3440x1440" : "1920x1080",
           still ? (idle ? "static idle" : "static full") : "changing",cursors[mode]);

    Codec *codec=nullptr, *decoder=nullptr;
    auto opened = Clock::now();
    auto hr = video_open(w,h,2,&codec);
    if (FAILED(hr) || !codec) {
        printf("Hardware encoder open failed 0x%08lx\n",hr);
        return 1;
    }
    double init = ms(Clock::now()-opened);
    hr = video_open(w,h,0,&decoder);
    if (FAILED(hr) || !decoder) {
        printf("Decoder open failed 0x%08lx\n",hr);
        video_close(codec);
        return 1;
    }
    video_configure(codec,100,idle);
    // 30 warmup calls, then 120 calls in two seconds. Include startup in the idle test.
    constexpr int duration=2, fps=60, ticks=duration*fps;
    int warmup = (still && idle) ? 0 : 30;
    std::vector<double> captureTime, decodeTime;
    int frames=0, decoded=0, wrong=0, pointer=0, transitions=0, previous=-1, badOrder=0;
    unsigned long long bytes = 0;
    constexpr UINT rates[] = {100,75,50,100};
    UINT applied[4]{};
    auto begin = Clock::now();
    for (int tick=-warmup; tick<ticks; ++tick) {
        if (tick==0) begin=Clock::now();
        auto deadline = begin + std::chrono::nanoseconds((tick<0 ? tick+warmup : tick)*1000000000LL/fps);
        waitUntil(deadline);
        if (!still && tick>=0 && tick%30==0) {
            video_configure(codec,rates[tick/30],idle);
            applied[tick/30] = video_test_rate(codec);
        }
        auto t = Clock::now();
        int n = video_capture(codec,packet.data(),DWORD(packet.size()));
        auto c = Clock::now();
        if (tick>=0) captureTime.push_back(ms(c-t));
        if (n<0) {
            printf("video_capture error 0x%08x tick %d\n",n,tick);
            ++wrong;
            break;
        }
        if (!n) continue;
        if (tick>=0) { ++frames; bytes+=n; }
        int got = video_process(decoder,packet.data(),n,pixels.data(),DWORD(pixels.size()));
        if (tick>=0) decodeTime.push_back(ms(Clock::now()-c));
        if (!got) continue;
        if (got<0 || size_t(got)!=pixels.size()) {
            printf("Unexpected video_process result 0x%08x tick %d\n",got,tick);
            ++wrong;
            break;
        }
        if (tick<0) continue;
        ++decoded;
        const BYTE* sample = &pixels[4*(w*(h/4)+w/4)];
        const BYTE* cursor = &pixels[4*(mode==Clipped ? w*16+16 : w*(h/2)+w/2)];
        const int rgb[] = {sample[2],sample[1],sample[0]};
        int color = int(std::max_element(rgb,rgb+3)-rgb);
        if (rgb[color]<230 || rgb[(color+1)%3]>25 || rgb[(color+2)%3]>25 || sample[3]!=255 ||
            (still && color!=0)) ++wrong;
        if (matchesPointer(mode,cursor,sample)) ++pointer;
        if (previous>=0 && color!=previous) {
            ++transitions;
            if (color!=(previous+1)%3) ++badOrder;
        }
        previous = color;
    }
    waitUntil(begin+std::chrono::seconds(duration));
    double elapsed = Seconds(Clock::now()-begin).count();
    video_close(decoder);
    video_close(codec);
    printf("  open %.1f ms, %.3f s, encoded %d, decoded %d (%.2f fps), %.2f Mbps\n",
           init,elapsed,frames,decoded,decoded/elapsed,8.0*bytes/elapsed/1e6);
    timings("capture call",captureTime);
    timings("decode",decodeTime);
    printf("  errors %d, cursor %d/%d, transitions %d, out of order %d\n",
           wrong,pointer,decoded,transitions,badOrder);
    // Drivers may decline dynamic bitrate changes. The stream must survive either way.
    if (!still) printf("  rate requests 100/75/50/100, accepted %u/%u/%u/%u\n",
                       applied[0],applied[1],applied[2],applied[3]);
    if (wrong || badOrder || pointer!=decoded) return 1;
    if (still && idle) return decoded<1 || decoded>6;
    return decoded<90 || (!still && transitions<8);
}

int main() {
    if (!checkRows()) return 1;
    timeBeginPeriod(1);
    int status = run(false,false);
    status |= run(true,false);
    status |= run(true,true);
    status |= run(true,true,White,false);
    status |= run(true,false,Clipped);
    status |= run(true,false,Mono);
    status |= run(true,false,Masked);
    timeEndPeriod(1);
    return status;
}
