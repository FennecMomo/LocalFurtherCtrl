#include "desktop.h"

extern "C" __declspec(dllexport) Desktop* OpenDesktopCapture(UINT width, UINT height) {
    return FindPrimary(width, height);
}

extern "C" __declspec(dllexport) int ReadDesktopFrame(Desktop* d, BYTE* target, UINT stride, UINT timeout) {
    return d ? d->read(target, stride, timeout) : -1;
}

extern "C" __declspec(dllexport) void CloseDesktopCapture(Desktop* d) { delete d; }
