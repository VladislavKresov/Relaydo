// Minimal Windows Media Foundation bridge. No software encoders, no third-party binaries.
#define NOMINMAX
#include <windows.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <codecapi.h>
#include <wmcodecdsp.h>
#include <wrl/client.h>
#include <algorithm>
#include <cstring>
#include <memory>
#include <execution>

// Keep conversions in disjoint row ranges. No network fragments or out-of-order frames.
template<class Convert>
static void convertRows(UINT height, Convert convert) {
    constexpr UINT bands[] = {0,1,2,3,4,5,6,7};
    std::for_each(std::execution::par, std::begin(bands), std::end(bands), [&](UINT band) {
        for (UINT y=height*band/8; y<height*(band+1)/8; ++y) convert(y);
    });
}

using Microsoft::WRL::ComPtr;
static void check(HRESULT hr) { if (FAILED(hr)) throw hr; }
static BYTE clip(int n) { return static_cast<BYTE>(std::clamp(n, 0, 255)); }

struct Thread {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    ~Thread() { if (SUCCEEDED(hr)) CoUninitialize(); }
};

struct Codec {
    UINT w, h;
    bool encode;
    LONGLONG pts = 0;
    ComPtr<IMFTransform> transform;
    ComPtr<IMFMediaEventGenerator> events;
    ComPtr<IMFActivate> activation;
    UINT inputs = 0, outputs = 0;
    LONG stride;
    UINT rows;
    Codec(UINT width, UINT height, bool encoder) :
        w(width), h(height), encode(encoder), stride(width), rows(height) {
        check(MFStartup(MF_VERSION));
    }
    ~Codec() {
        if (transform) {
            transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
            transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        }
        events.Reset();
        transform.Reset();
        if (activation) activation->ShutdownObject();
        activation.Reset();
        MFShutdown();
    }

    ComPtr<IMFMediaType> type(bool avc) {
        ComPtr<IMFMediaType> t;
        check(MFCreateMediaType(&t));
        check(t->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        check(t->SetGUID(MF_MT_SUBTYPE, avc ? MFVideoFormat_H264 : MFVideoFormat_NV12));
        check(MFSetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, w, h));
        check(MFSetAttributeRatio(t.Get(), MF_MT_FRAME_RATE, 60, 1));
        check(MFSetAttributeRatio(t.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
        check(t->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        if (avc && encode) {
            check(t->SetUINT32(MF_MT_AVG_BITRATE, w*h > 1280*800 ? 16000000 : w*h <= 854*480 ? 2200000 : 8000000));
            check(t->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Base));
        }
        return t;
    }

    void selectOutput() {
        ComPtr<IMFMediaType> t;
        for (DWORD i=0; i<128; ++i) {
            check(transform->GetOutputAvailableType(0, i, t.ReleaseAndGetAddressOf()));
            GUID fmt;
            check(t->GetGUID(MF_MT_SUBTYPE, &fmt));
            if (fmt != MFVideoFormat_NV12) continue;
            UINT x, y;
            check(MFGetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, &x, &y));
            // Some decoders expose the coded macroblock height (1088 for 1080p).
            // Chroma starts after the padded rows, not after the visible rectangle.
            if (x < w || x > ((w+15)&~15u) || y < h || y > ((h+15)&~15u)) throw E_INVALIDARG;
            stride = (LONG)MFGetAttributeUINT32(t.Get(), MF_MT_DEFAULT_STRIDE, x);
            if (stride < (LONG)w || stride > 4096) throw E_INVALIDARG;
            rows = y;
            check(transform->SetOutputType(0, t.Get(), 0));
            return;
        }
        throw E_FAIL;
    }

    void configure() {
        ComPtr<IMFAttributes> attrs;
        check(transform->GetAttributes(&attrs));
        if (encode) {
            check(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
            check(transform.As(&events));
        }
        attrs->SetUINT32(MF_LOW_LATENCY, TRUE);
        ComPtr<ICodecAPI> api;
        if (SUCCEEDED(transform.As(&api))) {
            VARIANT v = {};
            v.vt = VT_BOOL; v.boolVal = VARIANT_TRUE;
            api->SetValue(&CODECAPI_AVLowLatencyMode, &v);
            if (encode) {
                api->SetValue(&CODECAPI_AVEncCommonRealTime, &v);
                v.vt = VT_UI4; v.ulVal = 0;
                api->SetValue(&CODECAPI_AVEncMPVDefaultBPictureCount, &v);
                v.ulVal = 60;
                api->SetValue(&CODECAPI_AVEncMPVGOPSize, &v);
            }
        }
        auto avc = type(true);
        if (encode) {
            auto raw = type(false);
            check(transform->SetOutputType(0, avc.Get(), 0));
            check(transform->SetInputType(0, raw.Get(), 0));
        } else {
            check(transform->SetInputType(0, avc.Get(), 0));
            selectOutput();
        }
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
    }

    void poll() {
        while (events) {
            ComPtr<IMFMediaEvent> e;
            HRESULT hr = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &e);
            if (hr == MF_E_NO_EVENTS_AVAILABLE) break;
            check(hr);
            MediaEventType t;
            check(e->GetType(&t));
            check(e->GetStatus(&hr));
            check(hr);
            if (t == METransformNeedInput) ++inputs;
            if (t == METransformHaveOutput) ++outputs;
            if (t == MEError) throw E_FAIL;
        }
    }

    void feed(const BYTE* src, DWORD count) {
        DWORD size = encode ? w*h*3/2 : count;
        ComPtr<IMFSample> sample;
        ComPtr<IMFMediaBuffer> buf;
        check(MFCreateSample(&sample));
        check(MFCreateMemoryBuffer(size, &buf));
        BYTE* p;
        check(buf->Lock(&p, nullptr, nullptr));
        if (encode) {
            // BGRA -> limited range NV12, BT.601.
            convertRows(h, [&](UINT y) {
                BYTE* uv = p + w*(h+y/2);
                BYTE* luma = p + w*y;
                const BYTE* rgb = src + 4*w*y;
                for (UINT x=0; x<w; ++x, rgb+=4) {
                    int r=rgb[2], g=rgb[1], b=rgb[0];
                    *luma++ = BYTE(((66*r+129*g+25*b+128)>>8)+16);
                    if (((x|y)&1)==0) {
                        *uv++ = BYTE(((-38*r-74*g+112*b+128)>>8)+128);
                        *uv++ = BYTE(((112*r-94*g-18*b+128)>>8)+128);
                    }
                }
            });
        } else std::memcpy(p, src, count);
        check(buf->Unlock());
        check(buf->SetCurrentLength(size));
        check(sample->AddBuffer(buf.Get()));
        check(sample->SetSampleTime(pts));
        check(sample->SetSampleDuration(166667));
        pts += 166667;
        check(transform->ProcessInput(0, sample.Get(), 0));
    }

    int read(BYTE* dest, DWORD capacity) {
        for (int attempt=0; attempt<3; ++attempt) {
            MFT_OUTPUT_STREAM_INFO info = {};
            check(transform->GetOutputStreamInfo(0, &info));
            MFT_OUTPUT_DATA_BUFFER out = {};
            ComPtr<IMFSample> sample;
            ComPtr<IMFMediaBuffer> buf;
            if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
                if (info.cbSize > 16*1024*1024) throw E_INVALIDARG;
                check(MFCreateSample(&sample));
                check(MFCreateAlignedMemoryBuffer(std::max<DWORD>(info.cbSize,w*h*2), 31, &buf));
                check(sample->AddBuffer(buf.Get()));
                out.pSample = sample.Get();
                buf.Reset();
            }
            DWORD flags = 0;
            HRESULT hr = transform->ProcessOutput(0, 1, &out, &flags);
            if (out.pEvents) out.pEvents->Release();
            if (out.pSample != sample.Get()) sample.Attach(out.pSample);
            if (hr == MF_E_TRANSFORM_NEED_MORE_INPUT) return 0;
            if (!encode && hr == MF_E_TRANSFORM_STREAM_CHANGE) { selectOutput(); continue; }
            check(hr);
            if (!sample) return 0;
            check(sample->ConvertToContiguousBuffer(&buf));
            BYTE* p;
            DWORD len;
            check(buf->Lock(&p, nullptr, &len));
            bool ok = encode ? len<=capacity : (capacity>=w*h*4 && len>=stride*rows*3/2);
            if (ok && encode) std::memcpy(dest,p,len);
            else if (ok) {
                convertRows(h, [&](UINT y) {
                    BYTE* pixel = dest + 4*w*y;
                    const BYTE* uv = p+stride*(rows+y/2);
                    for (UINT x=0; x<w; ++x) {
                        int c=298*(int(p[y*stride+x])-16)+128, d=uv[x&~1]-128, e=uv[x|1]-128;
                        *pixel++ = clip((c+516*d)>>8);
                        *pixel++ = clip((c-100*d-208*e)>>8);
                        *pixel++ = clip((c+409*e)>>8);
                        *pixel++ = 255;
                    }
                });
            }
            check(buf->Unlock());
            if (!ok) throw E_INVALIDARG;
            return encode ? len : w*h*4;
        }
        throw E_FAIL;
    }
};

#define API extern "C" __declspec(dllexport)
API HRESULT video_open(UINT w, UINT h, int encode, Codec** result) {
    Thread thread;
    if (!result || w<16 || h<16 || w>1920 || h>1920 || w*h>1920*1080 || (w|h)&1) return E_INVALIDARG;
    *result = nullptr;
    try {
        if (!encode) {
            auto c = std::make_unique<Codec>(w,h,false);
            check(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&c->transform)));
            c->configure();
            *result = c.release();
            return S_OK;
        }
        auto runtime = std::make_unique<Codec>(w,h,true);
        MFT_REGISTER_TYPE_INFO in = {MFMediaType_Video, MFVideoFormat_NV12};
        MFT_REGISTER_TYPE_INFO out = {MFMediaType_Video, MFVideoFormat_H264};
        IMFActivate** list = nullptr;
        UINT32 count = 0;
        check(MFTEnumEx(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
                        &in, &out, &list, &count));
        HRESULT last = MF_E_TOPO_CODEC_NOT_FOUND;
        for (UINT i=0; i<count; ++i) {
            ComPtr<IMFActivate> a;
            a.Attach(list[i]);
            if (*result) continue;
            try {
                auto c = std::make_unique<Codec>(w,h,true);
                c->activation = a;
                check(a->ActivateObject(IID_PPV_ARGS(&c->transform)));
                c->configure();
                *result = c.release();
                last = S_OK;
            } catch (HRESULT hr) { last=hr; }
              catch (...) { last=E_FAIL; }
        }
        CoTaskMemFree(list);
        return last;
    } catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
}

API int video_process(Codec* c, const BYTE* data, DWORD size, BYTE* dst, DWORD capacity) {
    Thread thread;
    if (!c || !data || !dst || !size || (c->encode && size != c->w*c->h*4)) return E_INVALIDARG;
    try {
        if (!c->encode) { c->feed(data, size); return c->read(dst,capacity); }
        c->poll();
        // Some async encoders request the next sample only after ProcessOutput.
        // Drain first and submit a new sample within the SAME capture interval.
        int bytes = 0;
        if (c->outputs) {
            --c->outputs;
            bytes = c->read(dst,capacity);
            c->poll();
        }
        if (c->inputs) { --c->inputs; c->feed(data,size); }
        return bytes;
    } catch (HRESULT hr) { return hr; } catch (...) { return E_FAIL; }
}

API void video_close(Codec* c) {
    Thread thread;
    delete c;
}
