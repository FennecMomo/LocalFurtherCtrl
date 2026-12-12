#include "present.h"

namespace video {
struct Decoder : Codec {
    ComPtr<ID3D11Texture2D> bgra, staging;
    Presenter view;
    ~Decoder() { stop(); }

    void setOutput() {
        for (DWORD index = 0; ; ++index) {
            ComPtr<IMFMediaType> t;
            check(transform->GetOutputAvailableType(0, index, &t));
            GUID fmt;
            check(t->GetGUID(MF_MT_SUBTYPE, &fmt));
            if (fmt != MFVideoFormat_NV12) continue;
            UINT w, h;
            check(MFGetAttributeSize(t.Get(), MF_MT_FRAME_SIZE, &w, &h));
            if (w < width || h < height || w > width + 31 || h > height + 31) throw MF_E_INVALIDMEDIATYPE;
            check(transform->SetOutputType(0, t.Get(), 0));
            return;
        }
    }

    void open(UINT w, UINT h, UINT rate) {
        setup(w, h, rate);
        ComPtr<ID3D11Device> device;
        ComPtr<ID3D11DeviceContext> context;
        check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | D3D11_CREATE_DEVICE_VIDEO_SUPPORT, nullptr, 0,
            D3D11_SDK_VERSION, &device, nullptr, &context));
        gpu.attach(device.Get(), context.Get());
        convert.open(gpu, w, h, w, h, fps, false);
        bgra = gpu.texture(w, h, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_BIND_RENDER_TARGET);
        check(CoCreateInstance(CLSID_CMSH264DecoderMFT, nullptr, CLSCTX_INPROC_SERVER, IID_PPV_ARGS(&transform)));
        configure();
        auto input = type(MFVideoFormat_H264);
        check(transform->SetInputType(0, input.Get(), 0));
        setOutput();
        begin();
    }

    void decode(const BYTE* payload, UINT length) {
        if (!length) throw E_INVALIDARG;
        ComPtr<IMFMediaBuffer> data;
        check(MFCreateMemoryBuffer(length, &data));
        BYTE* dst = nullptr;
        check(data->Lock(&dst, nullptr, nullptr));
        memcpy(dst, payload, length);
        check(data->Unlock());
        check(data->SetCurrentLength(length));
        submit(data.Get());

        ComPtr<IMFSample> decoded;
        HRESULT result = receive(decoded);
        if (result == MF_E_TRANSFORM_STREAM_CHANGE) {
            setOutput();
            decoded.Reset();
            result = receive(decoded);
        }
        check(result);
        ComPtr<IMFMediaBuffer> buffer;
        check(decoded->GetBufferByIndex(0, &buffer));
        ComPtr<IMFDXGIBuffer> surface;
        check(buffer.As(&surface));
        ComPtr<ID3D11Texture2D> image;
        UINT slice = 0;
        check(surface->GetResource(IID_PPV_ARGS(&image)));
        check(surface->GetSubresourceIndex(&slice));
        convert.convert(image.Get(), slice, bgra.Get());
    }

    bool present(HWND window, BYTE* pixels, UINT stride) {
        if (view.show(gpu.device.Get(), gpu.context.Get(), window, width, height, bgra.Get())) return true;
        if (!pixels || stride < width * 4) throw E_INVALIDARG;
        // Read back only if DXGI presentation was unavailable.
        if (!staging) staging = gpu.texture(width, height, DXGI_FORMAT_B8G8R8A8_UNORM, 0);
        gpu.context->CopyResource(staging.Get(), bgra.Get());
        D3D11_MAPPED_SUBRESOURCE map{};
        check(gpu.context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map));
        for (UINT y = 0; y < height; ++y)
            memcpy(pixels + stride * y, static_cast<BYTE*>(map.pData) + map.RowPitch * y, width * 4);
        gpu.context->Unmap(staging.Get(), 0);
        return false;
    }
};
}

using video::Decoder;
extern "C" __declspec(dllexport) HRESULT StartDecoder(UINT width, UINT height, UINT fps, Decoder** instance) {
    try {
        auto decoder = std::make_unique<Decoder>();
        decoder->open(width, height, fps);
        *instance = decoder.release();
        return S_OK;
    } catch (HRESULT hr) { return hr; }
      catch (...) { return E_FAIL; }
}

extern "C" __declspec(dllexport) HRESULT DecodeVideo(Decoder* d, const BYTE* data, UINT length) {
    try {
        d->decode(data, length);
        return S_OK;
    } catch (HRESULT hr) { return hr; }
      catch (...) { return E_FAIL; }
}

extern "C" __declspec(dllexport) HRESULT PresentVideo(Decoder* d, HWND window, BYTE* pixels, UINT stride) {
    try { return d->present(window, pixels, stride) ? S_OK : S_FALSE; }
    catch (HRESULT hr) { return hr; }
    catch (...) { return E_FAIL; }
}

extern "C" __declspec(dllexport) void CloseDecoder(Decoder* d) { delete d; }
