#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <shlobj.h>
#include <shlguid.h>
#include <exdisp.h>
#include <wrl/client.h>
#include <string>

using Microsoft::WRL::ComPtr;

namespace {
struct Apartment {
    HRESULT hr = CoInitializeEx(nullptr, COINIT_APARTMENTTHREADED);
    ~Apartment() { if (SUCCEEDED(hr)) CoUninitialize(); }
};

// Only bind the actual file pane beneath the point. Matching just the top-level
// Explorer window would also match hidden tabs and the navigation sidebar.
ComPtr<IFolderView2> match(IDispatch* window, HWND hit) {
    ComPtr<IServiceProvider> provider;
    ComPtr<IShellBrowser> browser;
    ComPtr<IShellView> view;
    ComPtr<IFolderView2> folder;
    HWND pane = nullptr;
    if (window && SUCCEEDED(window->QueryInterface(IID_PPV_ARGS(&provider))) &&
        SUCCEEDED(provider->QueryService(SID_STopLevelBrowser, IID_PPV_ARGS(&browser))) &&
        SUCCEEDED(browser->QueryActiveShellView(&view)) &&
        SUCCEEDED(view->GetWindow(&pane)) && pane && IsWindowVisible(pane) &&
        (pane == hit || IsChild(pane, hit))) view.As(&folder);
    return folder;
}

ComPtr<IFolderView2> resolve(HWND hit, bool desktop) {
    ComPtr<IShellWindows> windows;
    if (FAILED(CoCreateInstance(CLSID_ShellWindows, nullptr, CLSCTX_LOCAL_SERVER, IID_PPV_ARGS(&windows)))) return {};
    if (desktop) {
        VARIANT empty{};
        LONG id = 0;
        ComPtr<IDispatch> dispatch;
        if (windows->FindWindowSW(&empty, &empty, SWC_DESKTOP, &id, SWFO_NEEDDISPATCH, &dispatch) == S_OK)
            return match(dispatch.Get(), hit);
        return {};
    }

    long count = 0;
    windows->get_Count(&count);
    for (long i = 0; i < count; ++i) {
        VARIANT index{};
        index.vt = VT_I4;
        index.lVal = i;
        ComPtr<IDispatch> dispatch;
        if (windows->Item(index, &dispatch) != S_OK) continue;
        if (auto view = match(dispatch.Get(), hit)) return view;
    }
    return {};
}

bool isExplorer(HWND hit, bool& desktop) {
    HWND root = GetAncestor(hit, GA_ROOT);
    wchar_t name[64]{};
    if (!root || !GetClassNameW(root, name, 64)) return false;
    desktop = !wcscmp(name, L"WorkerW") || !wcscmp(name, L"Progman");
    return desktop || !wcscmp(name, L"CabinetWClass") || !wcscmp(name, L"ExploreWClass");
}

std::wstring paths(POINT point, bool selection) {
    HWND hit = WindowFromPoint(point);
    bool desktop = false;
    if (!isExplorer(hit, desktop)) return {};
    if (desktop && !selection) {
        PWSTR path = nullptr;
        if (FAILED(SHGetKnownFolderPath(FOLDERID_Desktop, 0, nullptr, &path))) return {};
        std::wstring value(path);
        CoTaskMemFree(path);
        return value;
    }

    auto folder = resolve(hit, desktop);
    if (!folder) return {};
    if (!selection) {
        ComPtr<IShellFolder> shell;
        if (FAILED(folder->GetFolder(IID_PPV_ARGS(&shell)))) return {};
        PIDLIST_ABSOLUTE id = nullptr;
        if (FAILED(SHGetIDListFromObject(shell.Get(), &id))) return {};
        PWSTR path = nullptr;
        HRESULT hr = SHGetNameFromIDList(id, SIGDN_FILESYSPATH, &path);
        CoTaskMemFree(id);
        if (FAILED(hr)) return {};
        std::wstring value(path);
        CoTaskMemFree(path);
        return value;
    }

    ComPtr<IShellItemArray> items;
    if (folder->GetSelection(FALSE, &items) != S_OK || !items) return {};
    DWORD count = 0;
    if (FAILED(items->GetCount(&count))) return {};
    std::wstring result;
    for (DWORD i = 0; i < count; i++) {
        ComPtr<IShellItem> item;
        PWSTR path = nullptr;
        if (FAILED(items->GetItemAt(i, &item)) || FAILED(item->GetDisplayName(SIGDN_FILESYSPATH, &path))) return {};
        if (i) result.push_back(L'\n');
        result.append(path);
        CoTaskMemFree(path);
    }
    return result;
}
}

extern "C" __declspec(dllexport) BOOL ExplorerPoint(int x, int y) {
    bool desktop = false;
    return isExplorer(WindowFromPoint({x,y}), desktop);
}

// Return only filesystem items. Newlines cannot appear in Explorer file names.
extern "C" __declspec(dllexport) BSTR ExplorerPaths(int x, int y, BOOL selection) {
    try {
        Apartment apartment;
        auto value = paths({x,y}, selection != FALSE);
        return value.empty() ? nullptr : SysAllocStringLen(value.data(), static_cast<UINT>(value.size()));
    } catch (...) { return nullptr; }
}
