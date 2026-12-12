#include "video_common.h"

namespace video {
struct Encoder : Codec {
    std::unique_ptr<Desktop> desktop;
    ComPtr<IMFActivate> activation;
    ComPtr<IMFMediaEventGenerator> events;
    ComPtr<ID3D11Texture2D> input;
    HANDLE timer = nullptr;
    UINT credits = 0;
    ULONGLONG opened = 0;

    ~Encoder() {
        stop();
        if (activation) activation->ShutdownObject();
        if (timer) CloseHandle(timer);
    }

    void pickEncoder() {
        ComPtr<IDXGIDevice> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        DXGI_ADAPTER_DESC desc{};
        check(gpu.device.As(&dxgi));
        check(dxgi->GetAdapter(&adapter));
        check(adapter->GetDesc(&desc));
        ComPtr<IMFAttributes> filter;
        check(MFCreateAttributes(&filter, 1));
        check(filter->SetBlob(MFT_ENUM_ADAPTER_LUID, reinterpret_cast<const BYTE*>(&desc.AdapterLuid), sizeof(LUID)));
        MFT_REGISTER_TYPE_INFO raw{MFMediaType_Video, MFVideoFormat_NV12};
        MFT_REGISTER_TYPE_INFO compressed{MFMediaType_Video, MFVideoFormat_H264};
        IMFActivate** list = nullptr;
        UINT count = 0;
        check(MFTEnum2(MFT_CATEGORY_VIDEO_ENCODER, MFT_ENUM_FLAG_HARDWARE | MFT_ENUM_FLAG_SORTANDFILTER,
            &raw, &compressed, filter.Get(), &list, &count));
        for (UINT i = 0; i < count; ++i) {
            if (!activation && SUCCEEDED(list[i]->ActivateObject(IID_PPV_ARGS(&transform)))) activation = list[i];
            list[i]->Release();
        }
        CoTaskMemFree(list);
        if (!activation) throw MF_E_TOPO_CODEC_NOT_FOUND;
        ComPtr<IMFAttributes> attrs;
        check(transform->GetAttributes(&attrs));
        check(attrs->SetUINT32(MF_TRANSFORM_ASYNC_UNLOCK, TRUE));
        check(transform.As(&events));
    }

    void open(UINT w, UINT h, UINT rate, UINT bitrate) {
        setup(w, h, rate);
        UINT sw = GetSystemMetrics(SM_CXSCREEN), sh = GetSystemMetrics(SM_CYSCREEN);
        desktop.reset(FindPrimary(sw, sh, true));
        if (!desktop) throw DXGI_ERROR_UNSUPPORTED;
        gpu.attach(desktop->device.Get(), desktop->context.Get());
        convert.open(gpu, sw, sh, w, h, rate, true);
        input = gpu.texture(sw, sh, DXGI_FORMAT_B8G8R8A8_UNORM, D3D11_BIND_RENDER_TARGET);
        pickEncoder();
        configure();
        set(CODECAPI_AVEncCommonRealTime, TRUE, true);
        set(CODECAPI_AVEncCommonLowLatency, TRUE, true);
        set(CODECAPI_AVEncCommonRateControlMode, eAVEncCommonRateControlMode_CBR);
        set(CODECAPI_AVEncCommonQualityVsSpeed, 10);
        set(CODECAPI_AVEncMPVDefaultBPictureCount, 0);
        set(CODECAPI_AVEncMPVGOPSize, rate);
        auto output = type(MFVideoFormat_H264);
        check(output->SetUINT32(MF_MT_MPEG2_PROFILE, eAVEncH264VProfile_Main));
        check(output->SetUINT32(MF_MT_AVG_BITRATE, bitrate));
        check(transform->SetOutputType(0, output.Get(), 0));
        auto nv12 = type(MFVideoFormat_NV12);
        check(transform->SetInputType(0, nv12.Get(), 0));
        timer = CreateWaitableTimerExW(nullptr, nullptr, CREATE_WAITABLE_TIMER_HIGH_RESOLUTION, TIMER_ALL_ACCESS);
        begin();
        opened = GetTickCount64();
    }

    // Never block the session indefinitely on a driver. Reject encoders that
    // require a queued batch of future frames before returning the first one.
    void waitFor(MediaEventType wanted) {
        if (wanted == METransformNeedInput && credits) { --credits; return; }
        const ULONGLONG end = GetTickCount64() + (frame <= 1 ? 800 : 180);
        while (GetTickCount64() < end) {
            ComPtr<IMFMediaEvent> e;
            HRESULT result = events->GetEvent(MF_EVENT_FLAG_NO_WAIT, &e);
            if (result == MF_E_NO_EVENTS_AVAILABLE) {
                LARGE_INTEGER delay{};
                delay.QuadPart = -2500;
                if (timer && SetWaitableTimer(timer, &delay, 0, nullptr, nullptr, FALSE)) WaitForSingleObject(timer, 5);
                else Sleep(1);
                continue;
            }
            check(result);
            MediaEventType kind;
            HRESULT status;
            check(e->GetStatus(&status));
            check(status);
            check(e->GetType(&kind));
            if (kind == wanted) return;
            if (kind == METransformNeedInput) ++credits;
            if (kind == MEError || kind == METransformHaveOutput) throw E_UNEXPECTED;
        }
        throw HRESULT_FROM_WIN32(ERROR_TIMEOUT);
    }

    UINT next(BYTE* target, UINT capacity) {
        const int result = desktop->acquire(1000 / fps, [&](ID3D11Texture2D* source) {
            gpu.context->CopyResource(input.Get(), source);
            return 1;
        });
        if (result < 0 || (!result && !frame && GetTickCount64() - opened > 1500)) throw DXGI_ERROR_ACCESS_LOST;
        if (!result) return 0;

        waitFor(METransformNeedInput);
        auto nv12 = gpu.texture(width, height, DXGI_FORMAT_NV12, D3D11_BIND_RENDER_TARGET);
        convert.convert(input.Get(), 0, nv12.Get());
        ComPtr<IMFMediaBuffer> surface;
        check(MFCreateDXGISurfaceBuffer(__uuidof(ID3D11Texture2D), nv12.Get(), 0, FALSE, &surface));
        check(surface->SetCurrentLength(width * height * 3 / 2));
        submit(surface.Get());
        waitFor(METransformHaveOutput);
        ComPtr<IMFSample> sample;
        check(receive(sample));
        ComPtr<IMFMediaBuffer> data;
        check(sample->ConvertToContiguousBuffer(&data));
        DWORD size = 0;
        check(data->GetCurrentLength(&size));
        if (!size || size > capacity) throw MF_E_BUFFERTOOSMALL;
        BYTE* ptr = nullptr;
        check(data->Lock(&ptr, nullptr, nullptr));
        memcpy(target, ptr, size);
        check(data->Unlock());
        return size;
    }
};
}

using video::Encoder;

extern "C" __declspec(dllexport) HRESULT OpenVideoEncoder(UINT width, UINT height, UINT fps, UINT bitrate, Encoder** instance) {
    try {
        auto encoder = std::make_unique<Encoder>();
        encoder->open(width, height, fps, bitrate);
        *instance = encoder.release();
        return S_OK;
    } catch (HRESULT hr) { return hr; }
      catch (...) { return E_FAIL; }
}

extern "C" __declspec(dllexport) HRESULT EncodeDesktop(Encoder* e, BYTE* target, UINT capacity, UINT* length) {
    try {
        *length = e->next(target, capacity);
        return S_OK;
    } catch (HRESULT hr) { return hr; }
      catch (...) { return E_FAIL; }
}

extern "C" __declspec(dllexport) void CloseEncoder(Encoder* e) { delete e; }
