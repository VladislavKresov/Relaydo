// The audio worker owns all WASAPI objects and releases them on the same thread.
#define NOMINMAX
#include <windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <wrl/client.h>
#include <algorithm>
#include <memory>

using Microsoft::WRL::ComPtr;
static void checkAudio(HRESULT hr) { if (FAILED(hr)) throw hr; }
#define AUDIO_API extern "C" __declspec(dllexport)

struct PlaybackMix {
    ComPtr<IAudioClient> client;
    ComPtr<IAudioCaptureClient> capture;
    ComPtr<IAudioRenderClient> speaker;
    UINT32 capacity = 0;
    void open(bool recording) {
        ComPtr<IMMDeviceEnumerator> devices;
        ComPtr<IMMDevice> output;
        checkAudio(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&devices)));
        checkAudio(devices->GetDefaultAudioEndpoint(eRender, eConsole, &output));
        checkAudio(output->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, (void**)client.GetAddressOf()));
        WAVEFORMATEX pcm = { WAVE_FORMAT_PCM, 1, 24000, 48000, 2, 16, 0 };
        DWORD flags = AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        if (recording) flags |= AUDCLNT_STREAMFLAGS_LOOPBACK;
        checkAudio(client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 1200000, 0, &pcm, nullptr));
        checkAudio(client->GetBufferSize(&capacity));
        if (recording) checkAudio(client->GetService(IID_PPV_ARGS(&capture)));
        else checkAudio(client->GetService(IID_PPV_ARGS(&speaker)));
        checkAudio(client->Start());
    }
};

AUDIO_API HRESULT audio_open(int recording, PlaybackMix** result) {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    if (FAILED(hr)) return hr;
    try {
        auto device = std::make_unique<PlaybackMix>();
        device->open(recording != 0);
        *result = device.release();
        return S_OK;
    } catch (HRESULT error) { hr = error; } catch (...) { hr = E_FAIL; }
    CoUninitialize();
    return hr;
}

AUDIO_API int audio_read(PlaybackMix* d, BYTE* dst, UINT32 limit) {
    if (!d || !d->capture || !dst) return E_INVALIDARG;
    UINT32 used = 0;
    try {
        while (used < limit) {
            UINT32 count = 0;
            checkAudio(d->capture->GetNextPacketSize(&count));
            if (!count || count > (limit - used)/2) break;
            BYTE* src = nullptr;
            DWORD flags = 0;
            checkAudio(d->capture->GetBuffer(&src, &count, &flags, nullptr, nullptr));
            if (count > (limit-used)/2) { d->capture->ReleaseBuffer(count); return E_FAIL; }
            if (flags & AUDCLNT_BUFFERFLAGS_SILENT) memset(dst+used, 0, count*2);
            else memcpy(dst+used, src, count*2);
            used += count*2;
            checkAudio(d->capture->ReleaseBuffer(count));
        }
        return used;
    } catch (HRESULT hr) { return hr; }
}

AUDIO_API HRESULT audio_write(PlaybackMix* d, const BYTE* src, UINT32 length) {
    if (!d || !d->speaker || !src || length%2) return E_INVALIDARG;
    try {
        UINT32 remaining = length/2;
        const auto deadline = GetTickCount64() + 230;
        while (remaining && GetTickCount64() < deadline) {
            UINT32 padding;
            checkAudio(d->client->GetCurrentPadding(&padding));
            UINT32 count = std::min(remaining,d->capacity-padding);
            if (!count) { Sleep(4); continue; }
            BYTE* dst = nullptr;
            checkAudio(d->speaker->GetBuffer(count,&dst));
            memcpy(dst,src,count*2);
            checkAudio(d->speaker->ReleaseBuffer(count,0));
            src += count*2;
            remaining -= count;
        }
        return S_OK;
    } catch (HRESULT hr) { return hr; }
}

AUDIO_API void audio_close(PlaybackMix* device) {
    if (!device) return;
    device->client->Stop();
    delete device;
    CoUninitialize();
}
