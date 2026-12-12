#pragma once
#include "desktop.h"
#include <d3d10.h>
#include <mfapi.h>
#include <mfidl.h>
#include <mferror.h>
#include <mftransform.h>
#include <wmcodecdsp.h>
#include <codecapi.h>
#include <algorithm>
#include <stdexcept>

namespace video {
inline void verify(HRESULT result, const char* file, int line) {
    if (FAILED(result)) {
        if (GetEnvironmentVariableW(L"LFC_TRACE", nullptr, 0)) fprintf(stderr, "%s:%d 0x%08lx\n", file, line, result);
        throw result;
    }
}
#define check(expr) verify((expr), __FILE__, __LINE__)

// Media Foundation is optional. This DLL is loaded only for the two game modes.
struct Media {
    Media() { check(MFStartup(MF_VERSION, MFSTARTUP_LITE)); }
    ~Media() { MFShutdown(); }
};

struct Device {
    ComPtr<IMFDXGIDeviceManager> manager;
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;

    void attach(ID3D11Device* gpu, ID3D11DeviceContext* immediate) {
        device = gpu;
        context = immediate;
        ComPtr<ID3D10Multithread> threads;
        check(context.As(&threads));
        threads->SetMultithreadProtected(TRUE);
        UINT token = 0;
        check(MFCreateDXGIDeviceManager(&token, &manager));
        check(manager->ResetDevice(gpu, token));
    }

    ComPtr<ID3D11Texture2D> texture(UINT w, UINT h, DXGI_FORMAT fmt, UINT bind) {
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.Format = fmt;
        desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
        desc.BindFlags = bind;
        desc.Usage = bind ? D3D11_USAGE_DEFAULT : D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = bind ? 0 : D3D11_CPU_ACCESS_READ;
        ComPtr<ID3D11Texture2D> result;
        check(device->CreateTexture2D(&desc, nullptr, &result));
        return result;
    }
};

// Both directions use the video processor for scale and BGRA <-> NV12.
struct Converter {
    ComPtr<ID3D11VideoDevice> gpu;
    ComPtr<ID3D11VideoContext> ctx;
    ComPtr<ID3D11VideoProcessorEnumerator> formats;
    ComPtr<ID3D11VideoProcessor> processor;

    void open(Device& d, UINT sw, UINT sh, UINT w, UINT h, UINT fps, bool encode) {
        check(d.device.As(&gpu));
        check(d.context.As(&ctx));
        D3D11_VIDEO_PROCESSOR_CONTENT_DESC desc{};
        desc.InputFrameFormat = D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE;
        desc.InputFrameRate = desc.OutputFrameRate = { fps, 1 };
        desc.InputWidth = sw;
        desc.InputHeight = sh;
        desc.OutputWidth = w;
        desc.OutputHeight = h;
        desc.Usage = D3D11_VIDEO_USAGE_PLAYBACK_NORMAL;
        check(gpu->CreateVideoProcessorEnumerator(&desc, &formats));
        check(gpu->CreateVideoProcessor(formats.Get(), 0, &processor));
        auto p = processor.Get();
        const RECT from{ 0, 0, LONG(sw), LONG(sh) }, to{ 0, 0, LONG(w), LONG(h) };
        ctx->VideoProcessorSetStreamSourceRect(p, 0, TRUE, &from);
        ctx->VideoProcessorSetStreamDestRect(p, 0, TRUE, &to);
        ctx->VideoProcessorSetOutputTargetRect(p, TRUE, &to);
        ctx->VideoProcessorSetStreamFrameFormat(p, 0, D3D11_VIDEO_FRAME_FORMAT_PROGRESSIVE);
        ctx->VideoProcessorSetStreamAutoProcessingMode(p, 0, FALSE);
        D3D11_VIDEO_PROCESSOR_COLOR_SPACE rgb{}, yuv{};
        rgb.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_0_255;
        yuv.Nominal_Range = D3D11_VIDEO_PROCESSOR_NOMINAL_RANGE_16_235;
        yuv.YCbCr_Matrix = 1; // BT.709
        ctx->VideoProcessorSetStreamColorSpace(p, 0, encode ? &rgb : &yuv);
        ctx->VideoProcessorSetOutputColorSpace(p, encode ? &yuv : &rgb);
    }

    void convert(ID3D11Texture2D* input, UINT slice, ID3D11Texture2D* output) {
        D3D11_VIDEO_PROCESSOR_INPUT_VIEW_DESC inDesc{};
        inDesc.ViewDimension = D3D11_VPIV_DIMENSION_TEXTURE2D;
        inDesc.Texture2D.ArraySlice = slice;
        ComPtr<ID3D11VideoProcessorInputView> in;
        check(gpu->CreateVideoProcessorInputView(input, formats.Get(), &inDesc, &in));
        D3D11_VIDEO_PROCESSOR_OUTPUT_VIEW_DESC outDesc{};
        outDesc.ViewDimension = D3D11_VPOV_DIMENSION_TEXTURE2D;
        ComPtr<ID3D11VideoProcessorOutputView> out;
        check(gpu->CreateVideoProcessorOutputView(output, formats.Get(), &outDesc, &out));
        D3D11_VIDEO_PROCESSOR_STREAM source{};
        source.Enable = TRUE;
        source.pInputSurface = in.Get();
        check(ctx->VideoProcessorBlt(processor.Get(), out.Get(), 0, 1, &source));
    }
};

struct Codec {
    Media media;
    Device gpu;
    Converter convert;
    ComPtr<IMFTransform> transform;
    UINT width = 0, height = 0, fps = 0;
    LONGLONG frame = 0;

    void setup(UINT w, UINT h, UINT rate) {
        if (!w || !h || w > 1920 || h > 1920 || (w | h) % 2 || (rate != 60 && rate != 120))
            throw E_INVALIDARG;
        width = w;
        height = h;
        fps = rate;
    }

    void set(const GUID& key, ULONG value, bool boolean = false) {
        ComPtr<ICodecAPI> api;
        if (FAILED(transform.As(&api))) return;
        VARIANT v{};
        if (boolean) { v.vt = VT_BOOL; v.boolVal = value ? VARIANT_TRUE : VARIANT_FALSE; }
        else { v.vt = VT_UI4; v.ulVal = value; }
        api->SetValue(&key, &v); // Optional tuning varies by display driver.
    }

    void configure() {
        ComPtr<IMFAttributes> settings;
        check(transform->GetAttributes(&settings));
        settings->SetUINT32(MF_LOW_LATENCY, TRUE);
        check(transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, reinterpret_cast<ULONG_PTR>(gpu.manager.Get())));
        set(CODECAPI_AVLowLatencyMode, TRUE, true);
    }

    ComPtr<IMFMediaType> type(GUID subtype) const {
        ComPtr<IMFMediaType> result;
        check(MFCreateMediaType(&result));
        check(result->SetGUID(MF_MT_MAJOR_TYPE, MFMediaType_Video));
        check(result->SetGUID(MF_MT_SUBTYPE, subtype));
        check(result->SetUINT32(MF_MT_INTERLACE_MODE, MFVideoInterlace_Progressive));
        check(MFSetAttributeSize(result.Get(), MF_MT_FRAME_SIZE, width, height));
        check(MFSetAttributeRatio(result.Get(), MF_MT_FRAME_RATE, fps, 1));
        check(MFSetAttributeRatio(result.Get(), MF_MT_PIXEL_ASPECT_RATIO, 1, 1));
        return result;
    }

    void begin() {
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_BEGIN_STREAMING, 0));
        check(transform->ProcessMessage(MFT_MESSAGE_NOTIFY_START_OF_STREAM, 0));
    }

    void submit(IMFMediaBuffer* data) {
        ComPtr<IMFSample> sample;
        check(MFCreateSample(&sample));
        check(sample->AddBuffer(data));
        check(sample->SetSampleTime(frame * 10000000 / fps));
        check(sample->SetSampleDuration(10000000 / fps));
        check(transform->ProcessInput(0, sample.Get(), 0));
        ++frame;
    }

    HRESULT receive(ComPtr<IMFSample>& received) {
        MFT_OUTPUT_STREAM_INFO info{};
        check(transform->GetOutputStreamInfo(0, &info));
        MFT_OUTPUT_DATA_BUFFER output{};
        if (!(info.dwFlags & MFT_OUTPUT_STREAM_PROVIDES_SAMPLES)) {
            ComPtr<IMFMediaBuffer> buffer;
            check(MFCreateMemoryBuffer(std::max(info.cbSize, width * height * 2UL), &buffer));
            check(MFCreateSample(&received));
            check(received->AddBuffer(buffer.Get()));
            output.pSample = received.Get();
        }
        DWORD flags = 0;
        HRESULT hr = transform->ProcessOutput(0, 1, &output, &flags);
        if (output.pEvents) output.pEvents->Release();
        if (output.pSample != received.Get()) received.Attach(output.pSample);
        if (SUCCEEDED(hr) && !received) return E_UNEXPECTED;
        return hr;
    }

    void stop() {
        if (!transform) return;
        transform->ProcessMessage(MFT_MESSAGE_COMMAND_FLUSH, 0);
        transform->ProcessMessage(MFT_MESSAGE_NOTIFY_END_STREAMING, 0);
        transform->ProcessMessage(MFT_MESSAGE_SET_D3D_MANAGER, 0);
        transform.Reset();
    }
};
}
