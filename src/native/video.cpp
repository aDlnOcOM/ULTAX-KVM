#include "capture.h"
#include <cfgmgr32.h>
#include <initguid.h>
#include <devpkey.h>
#include "display_contract.h"

#define API extern "C" __declspec(dllexport)
static bool adapterPath(wchar_t* path, ULONG capacity)
{
    auto id = ultaxDisplayInterface;
    return CM_Get_Device_Interface_ListW(&id, nullptr, path, capacity, CM_GET_DEVICE_INTERFACE_LIST_PRESENT)
        == CR_SUCCESS && path[0] != 0;
}

API int UltaxHasAdapter() noexcept
{
    wchar_t path[1024]{};
    return adapterPath(path, ARRAYSIZE(path));
}

API HANDLE UltaxAttach() noexcept
{
    wchar_t path[1024]{};
    if (!adapterPath(path, ARRAYSIZE(path))) return INVALID_HANDLE_VALUE;
    HANDLE file = CreateFileW(path, GENERIC_READ | GENERIC_WRITE, FILE_SHARE_READ | FILE_SHARE_WRITE,
        nullptr, OPEN_EXISTING, 0, nullptr);
    if (file == INVALID_HANDLE_VALUE) return file;
    DWORD bytes = 0;
    if (DeviceIoControl(file, attachMonitor, nullptr, 0, nullptr, 0, &bytes, nullptr)) return file;
    CloseHandle(file);
    return INVALID_HANDLE_VALUE;
}

struct Screen {
    HMONITOR monitor;
    int width, height, flags, x, y;
    wchar_t name[32], title[64], path[128];
};

struct Inventory {
    Screen* screens;
    int limit, used;
    std::vector<DISPLAYCONFIG_PATH_INFO> paths;
};

static bool isUltax(const wchar_t* path)
{
    wchar_t instance[MAX_DEVICE_ID_LEN]{};
    DEVPROPTYPE type{};
    ULONG length = sizeof(instance);
    if (CM_Get_Device_Interface_PropertyW(path, &DEVPKEY_Device_InstanceId, &type,
        reinterpret_cast<BYTE*>(instance), &length, 0) != CR_SUCCESS || type != DEVPROP_TYPE_STRING) return false;
    DEVINST device{};
    if (CM_Locate_DevNodeW(&device, instance, CM_LOCATE_DEVNODE_NORMAL) != CR_SUCCESS) return false;
    GUID container{};
    length = sizeof(container);
    return CM_Get_DevNode_PropertyW(device, &DEVPKEY_Device_ContainerId, &type,
        reinterpret_cast<BYTE*>(&container), &length, 0) == CR_SUCCESS &&
        type == DEVPROP_TYPE_GUID && container == ultaxMonitorContainer;
}

static BOOL CALLBACK collect(HMONITOR handle, HDC, LPRECT, LPARAM data)
{
    auto& list = *reinterpret_cast<Inventory*>(data);
    MONITORINFOEXW info{};
    info.cbSize = sizeof(info);
    if (list.used >= list.limit || !GetMonitorInfoW(handle, &info)) return FALSE;
    auto& screen = list.screens[list.used++];
    screen = {};
    screen.monitor = handle;
    screen.width = info.rcMonitor.right - info.rcMonitor.left;
    screen.height = info.rcMonitor.bottom - info.rcMonitor.top;
    screen.x = info.rcMonitor.left;
    screen.y = info.rcMonitor.top;
    screen.flags = (info.dwFlags & MONITORINFOF_PRIMARY) ? 1 : 0;
    wcscpy_s(screen.name, info.szDevice);
    for (auto& path : list.paths) {
        DISPLAYCONFIG_SOURCE_DEVICE_NAME src{};
        src.header = { DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME, sizeof(src), path.sourceInfo.adapterId, path.sourceInfo.id };
        if (DisplayConfigGetDeviceInfo(&src.header) || _wcsicmp(screen.name, src.viewGdiDeviceName)) continue;
        if (screen.path[0]) { screen.flags |= 4; break; } // Duplicate desktop source
        DISPLAYCONFIG_TARGET_DEVICE_NAME dest{};
        dest.header = { DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME, sizeof(dest), path.targetInfo.adapterId, path.targetInfo.id };
        if (DisplayConfigGetDeviceInfo(&dest.header)) continue;
        wcscpy_s(screen.title, dest.monitorFriendlyDeviceName);
        wcscpy_s(screen.path, dest.monitorDevicePath);
        // Bits 4 and 5 carry the clockwise quarter-turns of this display.
        if (path.targetInfo.rotation >= DISPLAYCONFIG_ROTATION_IDENTITY &&
            path.targetInfo.rotation <= DISPLAYCONFIG_ROTATION_ROTATE270)
            screen.flags |= (static_cast<int>(path.targetInfo.rotation) - 1) << 4;
        if (isUltax(screen.path)) screen.flags |= 8;
        auto type = path.targetInfo.outputTechnology;
        if (type == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_WIRED ||
            type == DISPLAYCONFIG_OUTPUT_TECHNOLOGY_INDIRECT_VIRTUAL) screen.flags |= 2;
    }
    return TRUE;
}

// The original export had a smaller stride. Reject a mixed installation.
API int UltaxScreensV2(Screen* screens, int limit) noexcept
try {
    if (!screens || limit < 1 || limit > 64) return -1;
    Inventory list{screens, limit, 0, {}};
    for (int i = 0; i < 3; i++) {
        UINT32 paths{}, modes{};
        if (GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, &paths, &modes)) break;
        list.paths.resize(paths);
        std::vector<DISPLAYCONFIG_MODE_INFO> mode(modes);
        LONG status = QueryDisplayConfig(QDC_ONLY_ACTIVE_PATHS, &paths, list.paths.data(), &modes, mode.data(), nullptr);
        if (status == ERROR_INSUFFICIENT_BUFFER) { list.paths.clear(); continue; }
        list.paths.resize(status ? 0 : paths);
        break;
    }
    if (!EnumDisplayMonitors(nullptr, nullptr, collect, reinterpret_cast<LPARAM>(&list))) return -1;
    return list.used;
} catch (...) { return -1; }

// Calls for a capture session stay on one dedicated MTA thread.
API Capture* UltaxCapture(HMONITOR monitor, const wchar_t* path, UINT w, UINT h) noexcept
{
    if (!monitor || !path || !path[0] || !w || !h || w > 4096 || h > 4096 || w * h > 4096 * 2160) {
        SetLastError(static_cast<DWORD>(E_INVALIDARG));
        return nullptr;
    }
    auto hr = RoInitialize(RO_INIT_MULTITHREADED);
    if (FAILED(hr)) { SetLastError(static_cast<DWORD>(hr)); return nullptr; }
    try {
        auto capture = std::make_unique<Capture>();
        if (!capture::GraphicsCaptureSession::IsSupported()) throw winrt::hresult_not_implemented();
        auto factory = winrt::get_activation_factory<capture::GraphicsCaptureItem, IGraphicsCaptureItemInterop>();
        winrt::check_hresult(factory->CreateForMonitor(monitor, winrt::guid_of<capture::GraphicsCaptureItem>(),
            winrt::put_abi(capture->item)));
        capture->prepare(w, h);
        // Recheck identity after binding. Windows can reuse an HMONITOR after hotplug.
        Screen screens[32]{};
        int n = UltaxScreensV2(screens, ARRAYSIZE(screens));
        for (int i = 0; i < n; ++i) {
            if (screens[i].monitor == monitor && !(screens[i].flags & 4) && !_wcsicmp(path, screens[i].path)) {
                capture->session.StartCapture();
                return capture.release();
            }
        }
        throw winrt::hresult_invalid_argument();
    } catch (const winrt::hresult_error& error) {
        hr = error.code().value;
    } catch (...) { hr = E_FAIL; }
    RoUninitialize();
    SetLastError(static_cast<DWORD>(hr));
    return nullptr;
}

API int UltaxReadCapture(Capture* capture, BYTE* data, UINT size) noexcept
try { return capture ? capture->next(data, size) : E_INVALIDARG; }
catch (const winrt::hresult_error& error) { return error.code().value; }
catch (...) { return E_FAIL; }

API void UltaxEndCapture(Capture* capture) noexcept
{
    if (!capture) return;
    delete capture;
    RoUninitialize();
}
