// Included from Video.cpp. Calls are serialized by the host's capture semaphore.
// Encoder profiles share this source only during active, authorized screen sharing.
#include <d3d11_4.h>
#include <dxgi1_2.h>
#include <mutex>
#include <vector>
#include "pointer_vertex.h"
#include "pointer_pixel.h"

namespace {
struct DesktopSource {
    UINT width = 0, height = 0;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<IDXGIOutputDuplication> duplication;
    ComPtr<ID3D11Texture2D> original, image;
    ComPtr<ID3D11ShaderResourceView> source, pointer;
    ComPtr<ID3D11RenderTargetView> target;
    ComPtr<ID3D11Buffer> params;
    ComPtr<ID3D11VertexShader> vs;
    ComPtr<ID3D11PixelShader> ps;
    DXGI_OUTDUPL_POINTER_POSITION position{};
    DXGI_OUTDUPL_POINTER_SHAPE_INFO shape{};
    UINT64 serial = 0;
    bool valid = false;

    DesktopSource() {
        ComPtr<IDXGIFactory1> factory;
        check(CreateDXGIFactory1(IID_PPV_ARGS(&factory)));
        ComPtr<IDXGIAdapter1> adapter;
        ComPtr<IDXGIOutput1> output;
        for (UINT i=0; !output; ++i) {
            check(factory->EnumAdapters1(i, adapter.ReleaseAndGetAddressOf()));
            for (UINT j=0; ; ++j) {
                ComPtr<IDXGIOutput> current;
                HRESULT hr = adapter->EnumOutputs(j,&current);
                if (hr == DXGI_ERROR_NOT_FOUND) break;
                check(hr);
                DXGI_OUTPUT_DESC d{};
                check(current->GetDesc(&d));
                if (!d.AttachedToDesktop || d.DesktopCoordinates.left || d.DesktopCoordinates.top) continue;
                if (d.Rotation != DXGI_MODE_ROTATION_IDENTITY) throw DXGI_ERROR_UNSUPPORTED;
                check(current.As(&output));
                break;
            }
        }
        check(D3D11CreateDevice(adapter.Get(),D3D_DRIVER_TYPE_UNKNOWN,nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT,
            nullptr,0,D3D11_SDK_VERSION,&device,nullptr,&context));
        ComPtr<ID3D11Multithread> thread;
        check(context.As(&thread));
        thread->SetMultithreadProtected(TRUE);
        UINT token;
        check(MFCreateDXGIDeviceManager(&token,&manager));
        check(manager->ResetDevice(device.Get(),token));
        check(output->DuplicateOutput(device.Get(),&duplication));
        DXGI_OUTDUPL_DESC info{};
        duplication->GetDesc(&info);
        width = info.ModeDesc.Width;
        height = info.ModeDesc.Height;
        if (width != UINT(GetSystemMetrics(SM_CXSCREEN)) || height != UINT(GetSystemMetrics(SM_CYSCREEN)))
            throw DXGI_ERROR_UNSUPPORTED;
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = width;
        desc.Height = height;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        check(device->CreateTexture2D(&desc,nullptr,&original));
        check(device->CreateShaderResourceView(original.Get(),nullptr,&source));
        desc.BindFlags = D3D11_BIND_RENDER_TARGET | D3D11_BIND_SHADER_RESOURCE;
        check(device->CreateTexture2D(&desc,nullptr,&image));
        check(device->CreateRenderTargetView(image.Get(),nullptr,&target));
        check(device->CreateVertexShader(pointer_vertex,sizeof(pointer_vertex),nullptr,&vs));
        check(device->CreatePixelShader(pointer_pixel,sizeof(pointer_pixel),nullptr,&ps));
        D3D11_BUFFER_DESC b{};
        b.ByteWidth = 16;
        b.BindFlags = D3D11_BIND_CONSTANT_BUFFER;
        check(device->CreateBuffer(&b,nullptr,&params));
    }

    void updateShape(UINT bytes) {
        if (bytes > 16*1024*1024) throw E_INVALIDARG;
        std::vector<BYTE> buffer(bytes);
        check(duplication->GetFramePointerShape(bytes,buffer.data(),&bytes,&shape));
        if (!shape.Width || !shape.Height || shape.Width>2048 || shape.Height>4096 ||
            UINT64(shape.Pitch)*shape.Height > buffer.size()) throw E_INVALIDARG;
        if (shape.Type == DXGI_OUTDUPL_POINTER_SHAPE_TYPE_MONOCHROME) {
            if ((shape.Height&1) || shape.Pitch < (shape.Width+7)/8) throw E_INVALIDARG;
            shape.Height /= 2;
            std::vector<BYTE> expanded(4*shape.Width*shape.Height);
            for (UINT y=0; y<shape.Height; y++) for (UINT x=0; x<shape.Width; x++) {
                UINT at = y*shape.Pitch + x/8;
                BYTE mask = BYTE(0x80 >> (x%8));
                BYTE* out = &expanded[4*(y*shape.Width+x)];
                out[3] = (buffer[at]&mask) ? 255 : 0;
                out[2] = out[1] = out[0] = (buffer[at+shape.Pitch*shape.Height]&mask) ? 255 : 0;
            }
            shape.Pitch = shape.Width*4;
            buffer.swap(expanded);
        } else if (shape.Pitch < 4*shape.Width) throw E_INVALIDARG;
        D3D11_TEXTURE2D_DESC d{};
        d.Width = shape.Width;
        d.Height = shape.Height;
        d.MipLevels = d.ArraySize = d.SampleDesc.Count = 1;
        d.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        d.Usage = D3D11_USAGE_IMMUTABLE;
        d.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        D3D11_SUBRESOURCE_DATA data{buffer.data(),shape.Pitch,0};
        ComPtr<ID3D11Texture2D> texture;
        check(device->CreateTexture2D(&d,&data,&texture));
        check(device->CreateShaderResourceView(texture.Get(),nullptr,pointer.ReleaseAndGetAddressOf()));
    }

    void compose() {
        context->CopyResource(image.Get(),original.Get());
        if (!position.Visible) return; // Desktop composition already includes any software cursor.
        if (!pointer) throw DXGI_ERROR_UNSUPPORTED;
        LONG x=position.Position.x, y=position.Position.y;
        LONG left = std::max(0L,x), top = std::max(0L,y);
        LONG right = std::min(LONG(width),x+LONG(shape.Width)), bottom=std::min(LONG(height),y+LONG(shape.Height));
        if (left>=right || top>=bottom) return;
        D3D11_VIEWPORT viewport{float(left),float(top),float(right-left),float(bottom-top),0,1};
        LONG constants[] = {x,y,shape.Type != DXGI_OUTDUPL_POINTER_SHAPE_TYPE_COLOR,0};
        context->UpdateSubresource(params.Get(),0,nullptr,constants,0,0);
        context->OMSetRenderTargets(1,target.GetAddressOf(),nullptr);
        context->IASetPrimitiveTopology(D3D11_PRIMITIVE_TOPOLOGY_TRIANGLELIST);
        context->RSSetViewports(1,&viewport);
        context->VSSetShader(vs.Get(),nullptr,0);
        context->PSSetShader(ps.Get(),nullptr,0);
        context->PSSetConstantBuffers(0,1,params.GetAddressOf());
        ID3D11ShaderResourceView* inputs[] = {source.Get(),pointer.Get()};
        context->PSSetShaderResources(0,2,inputs);
        context->Draw(3,0);
        ID3D11ShaderResourceView* empty[] = {nullptr,nullptr};
        context->PSSetShaderResources(0,2,empty);
        context->OMSetRenderTargets(0,nullptr,nullptr);
    }

    void update() {
        DXGI_OUTDUPL_FRAME_INFO info{};
        ComPtr<IDXGIResource> frame;
        HRESULT hr = duplication->AcquireNextFrame(0,&info,&frame);
        if (hr == DXGI_ERROR_WAIT_TIMEOUT) return;
        check(hr);
        try {
            if (!valid || info.LastPresentTime.QuadPart) {
                ComPtr<ID3D11Texture2D> texture;
                check(frame.As(&texture));
                context->CopyResource(original.Get(),texture.Get());
            }
            if (info.LastMouseUpdateTime.QuadPart) position=info.PointerPosition;
            if (info.PointerShapeBufferSize) updateShape(info.PointerShapeBufferSize);
        } catch (...) { duplication->ReleaseFrame(); throw; }
        check(duplication->ReleaseFrame());
        compose();
        valid = true;
        ++serial;
    }
};

static std::shared_ptr<DesktopSource> sharedDesktop() {
    static std::mutex gate;
    static std::weak_ptr<DesktopSource> current;
    std::lock_guard<std::mutex> lock(gate);
    auto src = current.lock();
    if (!src) current = src = std::make_shared<DesktopSource>();
    return src;
}

// The allocator owns a bounded pool. Only reuse a texture after the asynchronous
// encoder has released its sample. All scaling and BGRA -> NV12 work stays on GPU.
struct GpuInput {
    std::shared_ptr<DesktopSource> desktop = sharedDesktop();
    ComPtr<ID3D11VideoDevice> device;
    ComPtr<ID3D11VideoContext> context;
    ComPtr<ID3D11VideoProcessorEnumerator> formats;
    ComPtr<ID3D11VideoProcessor> processor;
    ComPtr<ID3D11VideoProcessorInputView> input;
    ComPtr<IMFVideoSampleAllocatorEx> allocator;
    UINT64 last = 0, submitted = 0;
    bool refresh = true;
    bool idle = true;

    void configure(IMFTransform* encoder, IMFMediaType* type, UINT w, UINT h) {
        check(encoder->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER,ULONG_PTR(desktop->manager.Get())));
        check(desktop->device.As(&device));
        check(desktop->context.As(&context));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
        desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        desc.InputFrameRate = desc.OutputFrameRate = {60,1};
        desc.InputWidth = desktop->width;
        desc.InputHeight = desktop->height;
        desc.OutputWidth = w;
        desc.OutputHeight = h;
        desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        check(device->CreateVideoProcessorEnumerator(&desc,&formats));
        check(device->CreateVideoProcessor(formats.Get(),0,&processor));
        context->VideoProcessorSetStreamAutoProcessingMode(processor.Get(),0,FALSE);
        context->VideoProcessorSetStreamFrameFormat(processor.Get(),0,D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        RECT src{0,0,LONG(desc.InputWidth),LONG(desc.InputHeight)}, dst{0,0,LONG(w),LONG(h)};
        context->VideoProcessorSetStreamSourceRect(processor.Get(),0,TRUE,&src);
        context->VideoProcessorSetStreamDestRect(processor.Get(),0,TRUE,&dst);
        context->VideoProcessorSetOutputTargetRect(processor.Get(),TRUE,&dst);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb{}, yuv{};
        yuv.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        context->VideoProcessorSetStreamColorSpace(processor.Get(),0,&rgb);
        context->VideoProcessorSetOutputColorSpace(processor.Get(),&yuv);
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC view{};
        view.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        check(device->CreateVideoProcessorInputView(desktop->image.Get(),formats.Get(),&view,&input));

        check(MFCreateVideoSampleAllocatorEx(IID_PPV_ARGS(&allocator)));
        check(allocator->SetDirectXManager(desktop->manager.Get()));
        ComPtr<IMFAttributes> attrs;
        check(MFCreateAttributes(&attrs,2));
        check(attrs->SetUINT32(MF_SA_D3D11_BINDFLAGS,D3D11_BIND_RENDER_TARGET));
        check(attrs->SetUINT32(MF_SA_BUFFERS_PER_SAMPLE,1));
        check(allocator->InitializeSampleAllocatorEx(3,8,attrs.Get(),type));
    }

    ComPtr<IMFSample> acquire() {
        desktop->update();
        if (!desktop->valid) return {};
        // No changes: still allow forced key frames and a low-rate compatibility
        // refresh for older viewers, and never time out an idle RPC.
        auto now = GetTickCount64();
        if (idle && !refresh && last == desktop->serial && now-submitted < 450) return {};
        ComPtr<IMFSample> sample;
        HRESULT hr = allocator->AllocateSample(&sample);
        if (hr == MF_E_SAMPLEALLOCATOR_EMPTY) return {};
        check(hr);
        ComPtr<IMFMediaBuffer> buffer;
        ComPtr<IMFDXGIBuffer> dx;
        ComPtr<ID3D11Texture2D> texture;
        check(sample->GetBufferByIndex(0,&buffer));
        check(buffer.As(&dx));
        check(dx->GetResource(IID_PPV_ARGS(&texture)));
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC view{};
        view.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorOutputView> output;
        check(device->CreateVideoProcessorOutputView(texture.Get(),formats.Get(),&view,&output));
        D3D11_VIDEO_PROCESSOR_STREAM stream{};
        stream.Enable = TRUE;
        stream.pInputSurface = input.Get();
        check(context->VideoProcessorBlt(processor.Get(),output.Get(),0,1,&stream));
        desktop->context->Flush();
        refresh = false;
        last = desktop->serial;
        submitted = now;
        return sample;
    }
};
}
