#pragma once
#include "video_common.h"

namespace video {
// A dedicated child HWND is sized by WinForms to the aspect-correct viewport.
// Keep buffers at stream resolution and let DXGI scale on the GPU. The receiver
// never has to resize the swap chain while a frame is being submitted.
class Presenter {
    ComPtr<IDXGISwapChain1> chain;
    ComPtr<ID3D11Texture2D> buffer;
    HWND owner = nullptr;

    void connect(ID3D11Device* device, HWND window, UINT width, UINT height) {
        ComPtr<IDXGIDevice1> dxgi;
        ComPtr<IDXGIAdapter> adapter;
        ComPtr<IDXGIFactory2> factory;
        check(device->QueryInterface(IID_PPV_ARGS(&dxgi)));
        check(dxgi->GetAdapter(&adapter));
        check(adapter->GetParent(IID_PPV_ARGS(&factory)));
        check(dxgi->SetMaximumFrameLatency(1));

        DXGI_SWAP_CHAIN_DESC1 desc{};
        desc.Width = width;
        desc.Height = height;
        desc.Format = DXGI_FORMAT_B8G8R8A8_UNORM;
        desc.SampleDesc.Count = 1;
        desc.BufferUsage = DXGI_USAGE_RENDER_TARGET_OUTPUT;
        desc.BufferCount = 2;
        desc.Scaling = DXGI_SCALING_STRETCH;
        desc.SwapEffect = DXGI_SWAP_EFFECT_FLIP_DISCARD;
        desc.AlphaMode = DXGI_ALPHA_MODE_IGNORE;
        check(factory->CreateSwapChainForHwnd(device, window, &desc, nullptr, nullptr, &chain));
        factory->MakeWindowAssociation(window, DXGI_MWA_NO_ALT_ENTER);
        check(chain->GetBuffer(0, IID_PPV_ARGS(&buffer)));
        owner = window;
    }

public:
    // Presentation failure switches to the CPU presenter without interrupting
    // decoding or requesting a different codec from the sender.
    bool show(ID3D11Device* device, ID3D11DeviceContext* context, HWND window,
              UINT width, UINT height, ID3D11Texture2D* image) {
        if (!window) return false;
        try {
            if (!chain || owner != window) {
                reset();
                connect(device, window, width, height);
            }
            context->CopyResource(buffer.Get(), image);
            check(chain->Present(0, 0));
            return true;
        }
        catch (HRESULT) {
            reset();
            return false;
        }
    }

    void reset() { buffer.Reset(); chain.Reset(); owner = nullptr; }
};
}
