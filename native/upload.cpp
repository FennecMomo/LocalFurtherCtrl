#include "present.h"

namespace video {
struct Patch { int left, top, width, height; };

// Keep a persistent GPU copy for JPEG so small desktop updates only upload
// changed spans. Flip-discard buffers cannot themselves preserve those deltas.
struct DesktopUpload {
    ComPtr<ID3D11Device> device;
    ComPtr<ID3D11DeviceContext> context;
    ComPtr<ID3D11Texture2D> canvas;
    Presenter view;
    UINT width, height;

    void open(UINT w, UINT h) {
        width = w;
        height = h;
        check(D3D11CreateDevice(nullptr, D3D_DRIVER_TYPE_HARDWARE, nullptr,
            D3D11_CREATE_DEVICE_BGRA_SUPPORT, nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, &context));
        D3D11_TEXTURE2D_DESC desc{};
        desc.Width = w;
        desc.Height = h;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.ArraySize = desc.MipLevels = desc.SampleDesc.Count = 1;
        desc.Usage = D3D11_USAGE_DEFAULT;
        desc.BindFlags = D3D11_BIND_SHADER_RESOURCE;
        check(device->CreateTexture2D(&desc, nullptr, &canvas));
    }

    bool draw(HWND window, const BYTE* pixels, UINT stride, const Patch* patches, UINT count) {
        if (!pixels || stride < width * 4) return false;
        if (!count) {
            context->UpdateSubresource(canvas.Get(), 0, nullptr, pixels, stride, 0);
        } else {
            for (UINT i = 0; i < count; ++i) {
                auto& p = patches[i];
                if (p.left < 0 || p.top < 0 || p.width < 1 || p.height < 1 ||
                    UINT(p.left) + UINT(p.width) > width || UINT(p.top) + UINT(p.height) > height) return false;
                D3D11_BOX rect{UINT(p.left), UINT(p.top), 0, UINT(p.left + p.width), UINT(p.top + p.height), 1};
                context->UpdateSubresource(canvas.Get(), 0, &rect, pixels + stride * p.top + 4 * p.left, stride, 0);
            }
        }
        return view.show(device.Get(), context.Get(), window, width, height, canvas.Get());
    }
};
}

extern "C" __declspec(dllexport) video::DesktopUpload* OpenUpload(UINT width, UINT height) {
    try {
        auto u = std::make_unique<video::DesktopUpload>();
        u->open(width, height);
        return u.release();
    } catch (...) { return nullptr; }
}

extern "C" __declspec(dllexport) BOOL UploadFrame(video::DesktopUpload* upload, HWND window,
        const BYTE* pixels, UINT stride, const video::Patch* patches, UINT count) {
    return upload->draw(window, pixels, stride, patches, count);
}

extern "C" __declspec(dllexport) void CloseUpload(video::DesktopUpload* upload) { delete upload; }
