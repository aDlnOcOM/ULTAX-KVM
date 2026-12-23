#include "modes.h"
#include <dxgi1_4.h>
#include <d3d11.h>
#include <wrl/client.h>
#include "../native/display_contract.h"

using Microsoft::WRL::ComPtr;

struct Port {
    SRWLOCK lock;
    IDDCX_ADAPTER adapter;
    IDDCX_MONITOR monitor;
    WDFFILEOBJECT owner;
};
struct Adapter { LONG ready; };
struct Client { bool closing; };
struct Output {
    IDDCX_SWAPCHAIN chain;
    LUID renderer;
    HANDLE frame, stop, worker;
};
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(Port, portOf);
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(Adapter, adapterOf);
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(Client, clientOf);
WDF_DECLARE_CONTEXT_TYPE_WITH_NAME(Output, outputOf);

// Keep the OS swap chain moving. No frame data crosses the driver interface.
// The user session acquires its chosen output separately via Windows.Graphics.Capture.
static void pump(Output& output)
{
    ComPtr<IDXGIFactory4> factory;
    ComPtr<IDXGIAdapter> renderer;
    ComPtr<ID3D11Device> device;
    ComPtr<IDXGIDevice> graphics;
    if (FAILED(CreateDXGIFactory2(0, IID_PPV_ARGS(&factory))) ||
        FAILED(factory->EnumAdapterByLuid(output.renderer, IID_PPV_ARGS(&renderer))) ||
        FAILED(D3D11CreateDevice(renderer.Get(), D3D_DRIVER_TYPE_UNKNOWN, nullptr, D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            nullptr, 0, D3D11_SDK_VERSION, &device, nullptr, nullptr)) || FAILED(device.As(&graphics))) return;
    IDARG_IN_SWAPCHAINSETDEVICE binding{};
    binding.pDevice = graphics.Get();
    if (FAILED(IddCxSwapChainSetDevice(output.chain, &binding))) return;
    const HANDLE events[] = {output.stop, output.frame};
    while (WaitForSingleObject(output.stop, 0) == WAIT_TIMEOUT) {
        IDARG_OUT_RELEASEANDACQUIREBUFFER buffer{};
        HRESULT hr = IddCxSwapChainReleaseAndAcquireBuffer(output.chain, &buffer);
        if (hr == E_PENDING) {
            DWORD event = WaitForMultipleObjects(2, events, FALSE, 50);
            if (event == WAIT_OBJECT_0 + 1 || event == WAIT_TIMEOUT) continue;
            break;
        }
        if (FAILED(hr)) break;
        if (buffer.MetaData.pSurface) buffer.MetaData.pSurface->Release();
        if (FAILED(IddCxSwapChainFinishedProcessingFrame(output.chain))) break;
    }
}

static DWORD WINAPI run(void* data)
{
    auto& output = *static_cast<Output*>(data);
    pump(output);
    WdfObjectDelete(output.chain);
    return 0;
}

static void stop(Output* output)
{
    if (output->worker) {
        SetEvent(output->stop);
        WaitForSingleObject(output->worker, INFINITE);
        CloseHandle(output->worker);
    }
    if (output->stop) CloseHandle(output->stop);
    *output = {};
}

static NTSTATUS assign(IDDCX_MONITOR monitor, const IDARG_IN_SETSWAPCHAIN* in)
{
    auto output = outputOf(monitor);
    stop(output);
    output->chain = in->hSwapChain;
    output->renderer = in->RenderAdapterLuid;
    output->frame = in->hNextSurfaceAvailable;
    output->stop = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (output->stop) output->worker = CreateThread(nullptr, 0, run, output, 0, nullptr);
    if (!output->worker) {
        stop(output);
        WdfObjectDelete(in->hSwapChain);
    }
    return STATUS_SUCCESS;
}

static NTSTATUS attach(Port* port, WDFFILEOBJECT file)
{
    if (!file || clientOf(file)->closing || !port->adapter ||
        !InterlockedCompareExchange(&adapterOf(port->adapter)->ready, 0, 0))
        return STATUS_DEVICE_NOT_READY;
    if (port->monitor) return STATUS_DEVICE_BUSY;

    IDDCX_MONITOR_INFO info{};
    info.Size = sizeof(info);
    info.MonitorType = DISPLAYCONFIG_OUTPUT_TECHNOLOGY_HDMI;
    info.MonitorContainerId = ultaxMonitorContainer;
    info.MonitorDescription.Size = sizeof(info.MonitorDescription);
    info.MonitorDescription.Type = IDDCX_MONITOR_DESCRIPTION_TYPE_EDID;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, Output);
    attributes.EvtCleanupCallback = [](WDFOBJECT m) { stop(outputOf(m)); };
    IDARG_IN_MONITORCREATE in{};
    in.ObjectAttributes = &attributes;
    in.pMonitorInfo = &info;
    IDARG_OUT_MONITORCREATE out{};
    NTSTATUS status = IddCxMonitorCreate(port->adapter, &in, &out);
    if (!NT_SUCCESS(status)) return status;
    IDARG_OUT_MONITORARRIVAL arrived{};
    status = IddCxMonitorArrival(out.MonitorObject, &arrived);
    if (NT_SUCCESS(status)) {
        port->owner = file;
        port->monitor = out.MonitorObject;
    } else WdfObjectDelete(out.MonitorObject);
    return status;
}

static void control(WDFDEVICE device, WDFREQUEST request, size_t outSize, size_t inSize, ULONG code)
{
    NTSTATUS status = STATUS_INVALID_DEVICE_REQUEST;
    if (code == attachMonitor && !inSize && !outSize) {
        auto port = portOf(device);
        AcquireSRWLockExclusive(&port->lock);
        status = attach(port, WdfRequestGetFileObject(request));
        ReleaseSRWLockExclusive(&port->lock);
    }
    WdfRequestComplete(request, status);
}

static void cleanup(WDFFILEOBJECT file)
{
    auto port = portOf(WdfFileObjectGetDevice(file));
    AcquireSRWLockExclusive(&port->lock);
    clientOf(file)->closing = true;
    if (port->owner == file && port->monitor) {
        port->owner = nullptr;
        if (NT_SUCCESS(IddCxMonitorDeparture(port->monitor))) port->monitor = nullptr;
    }
    ReleaseSRWLockExclusive(&port->lock);
}

static NTSTATUS start(WDFDEVICE device, WDF_POWER_DEVICE_STATE)
{
    auto port = portOf(device);
    if (port->adapter) return STATUS_SUCCESS;
    IDDCX_ENDPOINT_VERSION version{};
    version.Size = sizeof(version);
    version.MajorVer = 1;
    IDDCX_ADAPTER_CAPS caps{};
    caps.Size = sizeof(caps);
    caps.MaxMonitorsSupported = 1;
    auto& details = caps.EndPointDiagnostics;
    details.Size = sizeof(details);
    details.GammaSupport = IDDCX_FEATURE_IMPLEMENTATION_NONE;
    details.TransmissionType = IDDCX_TRANSMISSION_TYPE_WIRED_OTHER;
    details.pEndPointFriendlyName = L"ULTAX Virtual Display";
    details.pEndPointManufacturerName = L"ULTAX KVM";
    details.pEndPointModelName = L"ULTAX Virtual Display";
    details.pHardwareVersion = details.pFirmwareVersion = &version;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, Adapter);
    IDARG_IN_ADAPTER_INIT in{};
    in.WdfDevice = device;
    in.pCaps = &caps;
    in.ObjectAttributes = &attributes;
    IDARG_OUT_ADAPTER_INIT out{};
    auto status = IddCxAdapterInitAsync(&in, &out);
    if (NT_SUCCESS(status)) port->adapter = out.AdapterObject;
    return status;
}

static NTSTATUS add(WDFDRIVER, PWDFDEVICE_INIT init)
{
    WDF_PNPPOWER_EVENT_CALLBACKS power;
    WDF_PNPPOWER_EVENT_CALLBACKS_INIT(&power);
    power.EvtDeviceD0Entry = start;
    WdfDeviceInitSetPnpPowerEventCallbacks(init, &power);
    WDF_FILEOBJECT_CONFIG files;
    WDF_FILEOBJECT_CONFIG_INIT(&files, WDF_NO_EVENT_CALLBACK, WDF_NO_EVENT_CALLBACK, cleanup);
    WDF_OBJECT_ATTRIBUTES client;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&client, Client);
    client.SynchronizationScope = WdfSynchronizationScopeNone;
    client.ExecutionLevel = WdfExecutionLevelPassive;
    WdfDeviceInitSetFileObjectConfig(init, &files, &client);
    IDD_CX_CLIENT_CONFIG config;
    IDD_CX_CLIENT_CONFIG_INIT(&config);
    config.EvtIddCxDeviceIoControl = control;
    config.EvtIddCxAdapterInitFinished = [](IDDCX_ADAPTER adapter, const IDARG_IN_ADAPTER_INIT_FINISHED* result) -> NTSTATUS {
        if (NT_SUCCESS(result->AdapterInitStatus)) InterlockedExchange(&adapterOf(adapter)->ready, 1);
        return STATUS_SUCCESS;
    };
    config.EvtIddCxAdapterCommitModes = [](IDDCX_ADAPTER, const IDARG_IN_COMMITMODES*) -> NTSTATUS { return STATUS_SUCCESS; };
    config.EvtIddCxParseMonitorDescription = [](const IDARG_IN_PARSEMONITORDESCRIPTION*, IDARG_OUT_PARSEMONITORDESCRIPTION*) -> NTSTATUS {
        return STATUS_NOT_SUPPORTED; // No EDID. The default modes describe this connector.
    };
    config.EvtIddCxMonitorGetDefaultDescriptionModes = modes;
    config.EvtIddCxMonitorQueryTargetModes = targets;
    config.EvtIddCxMonitorAssignSwapChain = assign;
    config.EvtIddCxMonitorUnassignSwapChain = [](IDDCX_MONITOR m) -> NTSTATUS { stop(outputOf(m)); return STATUS_SUCCESS; };
    auto status = IddCxDeviceInitConfig(init, &config);
    if (!NT_SUCCESS(status)) return status;
    WDF_OBJECT_ATTRIBUTES attributes;
    WDF_OBJECT_ATTRIBUTES_INIT_CONTEXT_TYPE(&attributes, Port);
    WDFDEVICE device{};
    status = WdfDeviceCreate(&init, &attributes, &device);
    if (!NT_SUCCESS(status)) return status;
    status = IddCxDeviceInitialize(device);
    if (!NT_SUCCESS(status)) return status;
    return WdfDeviceCreateDeviceInterface(device, &ultaxDisplayInterface, nullptr);
}

extern "C" DRIVER_INITIALIZE DriverEntry;
extern "C" NTSTATUS DriverEntry(PDRIVER_OBJECT object, PUNICODE_STRING path)
{
    WDF_DRIVER_CONFIG config;
    WDF_DRIVER_CONFIG_INIT(&config, add);
    return WdfDriverCreate(object, path, WDF_NO_OBJECT_ATTRIBUTES, &config, WDF_NO_HANDLE);
}
