#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <mmdeviceapi.h>
#include <audioclient.h>
#include <initguid.h>
#include <functiondiscoverykeys_devpkey.h>
#include <wrl/client.h>
#include <algorithm>
#include <cmath>
#include <memory>

using Microsoft::WRL::ComPtr;

namespace {
// Each endpoint is opened, used and closed on one audio worker thread.
struct Apartment {
    HRESULT result = CoInitializeEx(nullptr, COINIT_MULTITHREADED);
    ~Apartment() { if (SUCCEEDED(result)) CoUninitialize(); }
};

// Route 1 is VB-CABLE. Never replace a missing cable with a physical speaker.
bool cable(IMMDeviceEnumerator* devices, IMMDevice** result) {
    ComPtr<IMMDeviceCollection> collection;
    UINT count = 0;
    if (FAILED(devices->EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, &collection)) ||
        FAILED(collection->GetCount(&count))) return false;
    for (UINT i = 0; i < count; ++i) {
        ComPtr<IMMDevice> device;
        ComPtr<IPropertyStore> properties;
        if (FAILED(collection->Item(i, &device)) || FAILED(device->OpenPropertyStore(STGM_READ, &properties))) continue;
        PROPVARIANT name{};
        bool match = SUCCEEDED(properties->GetValue(PKEY_Device_FriendlyName, &name)) &&
            name.vt == VT_LPWSTR && name.pwszVal && _wcsnicmp(name.pwszVal, L"CABLE Input (VB-Audio", 21) == 0;
        PropVariantClear(&name);
        if (match) { *result = device.Detach(); return true; }
    }
    return false;
}

struct Endpoint {
    Apartment com;
    ComPtr<IAudioClient> client;
    ComPtr<IAudioCaptureClient> capture;
    ComPtr<IAudioRenderClient> speaker;
    HANDLE ready = CreateEventW(nullptr, FALSE, FALSE, nullptr);
    WAVEFORMATEX* mix = nullptr;
    UINT32 capacity = 0, rate = 0;
    bool floating = false;

    ~Endpoint() {
        if (client) client->Stop();
        capture.Reset();
        speaker.Reset();
        client.Reset();
        if (ready) CloseHandle(ready);
        CoTaskMemFree(mix);
    }

    bool open(UINT32 playbackRate, int route = 0, bool microphone = false) {
        if (FAILED(com.result) || !ready) return false;
        ComPtr<IMMDeviceEnumerator> devices;
        ComPtr<IMMDevice> device;
        if (FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL, IID_PPV_ARGS(&devices)))) return false;
        if (route == 1) {
            if (!cable(devices.Get(), &device)) return false;
        } else if (FAILED(devices->GetDefaultAudioEndpoint(microphone ? eCapture : eRender, eConsole, &device))) return false;
        if (FAILED(device->Activate(__uuidof(IAudioClient), CLSCTX_ALL, nullptr, &client))) return false;

        DWORD flags = AUDCLNT_STREAMFLAGS_EVENTCALLBACK;
        WAVEFORMATEX pcm{WAVE_FORMAT_PCM, 2, playbackRate, playbackRate * 4, 4, 16, 0};
        if (playbackRate == 0) {
            if (FAILED(client->GetMixFormat(&mix)) || !mix || !mix->nChannels) return false;
            DWORD tag = mix->wFormatTag;
            if (tag == WAVE_FORMAT_EXTENSIBLE && mix->cbSize >= 22)
                tag = reinterpret_cast<WAVEFORMATEXTENSIBLE*>(mix)->SubFormat.Data1;
            floating = tag == WAVE_FORMAT_IEEE_FLOAT && mix->wBitsPerSample == 32;
            if (!floating && (tag != WAVE_FORMAT_PCM || (mix->wBitsPerSample != 16 &&
                mix->wBitsPerSample != 24 && mix->wBitsPerSample != 32))) return false;
            if (mix->nBlockAlign != mix->nChannels * (mix->wBitsPerSample / 8)) return false;
            rate = mix->nSamplesPerSec;
            if (!microphone) flags |= AUDCLNT_STREAMFLAGS_LOOPBACK;
        } else {
            rate = playbackRate;
            flags |= AUDCLNT_STREAMFLAGS_AUTOCONVERTPCM | AUDCLNT_STREAMFLAGS_SRC_DEFAULT_QUALITY;
        }
        if (rate < 8000 || rate > 192000) return false;
        if (FAILED(client->Initialize(AUDCLNT_SHAREMODE_SHARED, flags, 600000, 0, mix ? mix : &pcm, nullptr)) ||
            FAILED(client->GetBufferSize(&capacity)) || FAILED(client->SetEventHandle(ready))) return false;
        if (mix ? FAILED(client->GetService(IID_PPV_ARGS(&capture))) :
                  FAILED(client->GetService(IID_PPV_ARGS(&speaker)))) return false;
        return SUCCEEDED(client->Start());
    }

    float sample(const BYTE* frame, unsigned channel) const {
        if (floating) return reinterpret_cast<const float*>(frame)[channel];
        const unsigned width = mix->wBitsPerSample / 8;
        const BYTE* p = frame + (channel + 1) * width - 2;
        return static_cast<short>(p[0] | (p[1] << 8)) / 32768.0f;
    }

    static short quantize(float v) {
        return static_cast<short>(std::clamp(v * 32768.0f, -32768.0f, 32767.0f));
    }

    int read(short* dst, UINT32 maxFrames) {
        UINT32 frames = 0;
        if (FAILED(capture->GetNextPacketSize(&frames))) return -1;
        if (!frames) {
            WaitForSingleObject(ready, 15);
            if (FAILED(capture->GetNextPacketSize(&frames))) return -1;
            if (!frames) return 0;
        }
        BYTE* input = nullptr;
        DWORD flags = 0;
        if (FAILED(capture->GetBuffer(&input, &frames, &flags, nullptr, nullptr))) return -1;
        bool silent = (flags & AUDCLNT_BUFFERFLAGS_SILENT) != 0;
        if (!silent && frames <= maxFrames) {
            for (UINT32 i = 0; i < frames; ++i, input += mix->nBlockAlign) {
                float left = sample(input, 0), right = mix->nChannels > 1 ? sample(input, 1) : left;
                // Preserve dialogue and surround channels on typical 5.1/7.1 endpoints.
                if (mix->nChannels >= 6) {
                    float center = sample(input, 2) * 0.7071f;
                    left += center + sample(input, 4) * 0.5f;
                    right += center + sample(input, 5) * 0.5f;
                    if (mix->nChannels >= 8) {
                        left += sample(input, 6) * 0.5f;
                        right += sample(input, 7) * 0.5f;
                    }
                }
                *dst++ = quantize(left);
                *dst++ = quantize(right);
            }
        }
        if (FAILED(capture->ReleaseBuffer(frames)) || frames > maxFrames) return -1;
        return silent ? 0 : static_cast<int>(frames);
    }

    int write(const BYTE* data, UINT32 frames) {
        UINT32 queued = 0;
        if (FAILED(client->GetCurrentPadding(&queued)) || queued > capacity) return -1;
        if (queued == capacity) {
            WaitForSingleObject(ready, 15);
            return 0;
        }
        // Prime only after silence/underrun. Do not add a delay per packet.
        UINT32 lead = queued == 0 ? std::min(rate / 100, capacity / 3) : 0;
        UINT32 count = std::min(frames, capacity - queued - lead);
        BYTE* output = nullptr;
        if (FAILED(speaker->GetBuffer(count + lead, &output))) return -1;
        if (lead) ZeroMemory(output, lead * 4);
        CopyMemory(output + lead * 4, data, count * 4);
        if (FAILED(speaker->ReleaseBuffer(count + lead, 0))) return -1;
        return static_cast<int>(count);
    }
};
}

extern "C" __declspec(dllexport) Endpoint* OpenSound(UINT32 playbackRate, UINT32* actualRate) {
    try {
        auto endpoint = std::make_unique<Endpoint>();
        if (!endpoint->open(playbackRate)) return nullptr;
        *actualRate = endpoint->rate;
        return endpoint.release();
    } catch (...) { return nullptr; }
}

extern "C" __declspec(dllexport) int VoiceRoute() {
    Apartment com;
    ComPtr<IMMDeviceEnumerator> devices;
    ComPtr<IMMDevice> device;
    if (FAILED(com.result) || FAILED(CoCreateInstance(__uuidof(MMDeviceEnumerator), nullptr, CLSCTX_ALL,
        IID_PPV_ARGS(&devices)))) return 0;
    if (cable(devices.Get(), &device)) return 1;
    return SUCCEEDED(devices->GetDefaultAudioEndpoint(eRender, eConsole, &device)) ? 2 : 0;
}

extern "C" __declspec(dllexport) Endpoint* OpenVoice(UINT32 playbackRate, int route, UINT32* actualRate) {
    try {
        auto endpoint = std::make_unique<Endpoint>();
        if (!endpoint->open(playbackRate, route, playbackRate == 0)) return nullptr;
        *actualRate = endpoint->rate;
        return endpoint.release();
    } catch (...) { return nullptr; }
}

extern "C" __declspec(dllexport) int ReadSound(Endpoint* endpoint, short* dst, UINT32 maxFrames) {
    return endpoint->read(dst, maxFrames);
}
extern "C" __declspec(dllexport) int WriteSound(Endpoint* endpoint, const BYTE* data, UINT32 frames) {
    return endpoint->write(data, frames);
}
extern "C" __declspec(dllexport) void CloseSound(Endpoint* endpoint) { delete endpoint; }
