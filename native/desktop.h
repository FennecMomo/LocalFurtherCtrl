#pragma once
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <d3d11.h>
#include <dxgi1_2.h>
#include <wrl/client.h>
#include <memory>
#include <chrono>
using Microsoft::WRL::ComPtr;

// The caller owns the BGRA destination. A timeout is not a new desktop image.
struct Desktop {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<IDXGIOutputDuplication> output;
    ComPtr<ID3D11Texture2D> staging;
    UINT width = 0, height = 0;

    bool open(IDXGIAdapter1* adapter, IDXGIOutput* monitor, UINT w, UINT h, bool video) {
        ComPtr<IDXGIOutput1> source;
        if (FAILED(monitor->QueryInterface(IID_PPV_ARGS(&source)))) return false;
        if (FAILED(D3D11CreateDevice(adapter, D3D_DRIVER_TYPE_UNKNOWN, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT | (video ? D3D11_CREATE_DEVICE_VIDEO_SUPPORT : 0),
            nullptr, 0, D3D11_SDK_VERSION,
            &device, nullptr, &context))) return false;
        if (FAILED(source->DuplicateOutput(device.Get(), &output))) return false;
        DXGI_OUTDUPL_DESC mode{};
        output->GetDesc(&mode);
        if (mode.ModeDesc.Width != w || mode.ModeDesc.Height != h ||
            mode.Rotation != DXGI_MODE_ROTATION_IDENTITY ||
            mode.ModeDesc.Format != DXGI_FORMAT_B8G8R8A8_UNORM) return false;
        width = w;
        height = h;
        if (video) return true;
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.MipLevels = desc.ArraySize = desc.SampleDesc.Count = 1;
        desc.Format = mode.ModeDesc.Format;
        desc.Usage = D3D11_USAGE_STAGING;
        desc.CPUAccessFlags = D3D11_CPU_ACCESS_READ;
        return SUCCEEDED(device->CreateTexture2D(&desc, nullptr, &staging));
    }

    template<typename F>
    int acquire(UINT timeout, F consume) {
        using namespace std::chrono;
        const auto deadline = steady_clock::now() + milliseconds(timeout);
        for (;;) {
            DXGI_OUTDUPL_FRAME_INFO info{};
            ComPtr<IDXGIResource> resource;
            HRESULT hr = output->AcquireNextFrame(timeout, &info, &resource);
            if (hr == DXGI_ERROR_WAIT_TIMEOUT) return 0;
            if (FAILED(hr)) return -1;
            struct Release {
                IDXGIOutputDuplication* owner;
                ~Release() { owner->ReleaseFrame(); }
            } release{output.Get()};
            if (info.LastPresentTime.QuadPart != 0) {
                ComPtr<ID3D11Texture2D> frame;
                if (FAILED(resource.As(&frame))) return -1;
                return consume(frame.Get());
            }
            // A pointer-only notification should not consume the whole capture slot.
            const auto remaining = ceil<milliseconds>(deadline - steady_clock::now()).count();
            if (remaining <= 0) return 0;
            timeout = UINT(remaining);
        }
    }

    int read(BYTE* target, UINT stride, UINT timeout) {
        if (!target || stride < width * 4) return -1;
        return acquire(timeout, [&](ID3D11Texture2D* frame) {
            context->CopyResource(staging.Get(), frame);
            D3D11_MAPPED_SUBRESOURCE map{};
            if (FAILED(context->Map(staging.Get(), 0, D3D11_MAP_READ, 0, &map))) return -1;
            for (UINT y = 0; y < height; ++y)
                memcpy(target + y * stride, static_cast<BYTE*>(map.pData) + y * map.RowPitch, width * 4);
            context->Unmap(staging.Get(), 0);
            return 1;
        });
    }
};

inline Desktop* FindPrimary(UINT width, UINT height, bool video = false) {
    ComPtr<IDXGIFactory1> factory;
    if (FAILED(CreateDXGIFactory1(IID_PPV_ARGS(&factory)))) return nullptr;
    const HMONITOR primary = MonitorFromPoint({0, 0}, MONITOR_DEFAULTTOPRIMARY);
    for (UINT i = 0; ; ++i) {
        ComPtr<IDXGIAdapter1> adapter;
        if (FAILED(factory->EnumAdapters1(i, &adapter))) break;
        for (UINT j = 0; ; ++j) {
            ComPtr<IDXGIOutput> monitor;
            if (FAILED(adapter->EnumOutputs(j, &monitor))) break;
            DXGI_OUTPUT_DESC desc{};
            if (FAILED(monitor->GetDesc(&desc)) || desc.Monitor != primary) continue;
            auto capture = std::make_unique<Desktop>();
            if (capture->open(adapter.Get(), monitor.Get(), width, height, video)) return capture.release();
            return nullptr;
        }
    }
    return nullptr;
}
