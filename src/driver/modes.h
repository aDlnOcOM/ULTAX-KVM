#pragma once
#define NOMINMAX
#include <windows.h>
#include <bugcodes.h>
#include <wudfwdm.h>
#include <wdf.h>
#include <iddcx.h>

constexpr struct { UINT width, height, hz; } sizes[] = {
    {1920,1080,60}, {1600,900,60}, {1280,720,60}, {2560,1440,60}, {3840,2160,30}
};
constexpr UINT count = ARRAYSIZE(sizes);
static DISPLAYCONFIG_VIDEO_SIGNAL_INFO signal(UINT index, bool target)
{
    auto [w, h, hz] = sizes[index];
    DISPLAYCONFIG_VIDEO_SIGNAL_INFO info{};
    info.activeSize = info.totalSize = {w, h};
    info.AdditionalSignalInfo.videoStandard = 255;
    info.AdditionalSignalInfo.vSyncFreqDivider = target ? 1 : 0;
    info.scanLineOrdering = DISPLAYCONFIG_SCANLINE_ORDERING_PROGRESSIVE;
    info.vSyncFreq = {hz, 1};
    info.hSyncFreq = {hz * h, 1};
    info.pixelRate = static_cast<UINT64>(hz) * h * w;
    return info;
}

static NTSTATUS modes(IDDCX_MONITOR, const IDARG_IN_GETDEFAULTDESCRIPTIONMODES* in,
    IDARG_OUT_GETDEFAULTDESCRIPTIONMODES* out)
{
    out->DefaultMonitorModeBufferOutputCount = count;
    out->PreferredMonitorModeIdx = 0;
    if (!in->DefaultMonitorModeBufferInputCount) return STATUS_SUCCESS;
    if (in->DefaultMonitorModeBufferInputCount < count) return STATUS_BUFFER_TOO_SMALL;
    for (UINT i = 0; i < count; ++i) {
        auto& mode = in->pDefaultMonitorModes[i];
        mode = {};
        mode.Size = sizeof(mode);
        mode.Origin = IDDCX_MONITOR_MODE_ORIGIN_DRIVER;
        mode.MonitorVideoSignalInfo = signal(i, false);
    }
    return STATUS_SUCCESS;
}

static NTSTATUS targets(IDDCX_MONITOR, const IDARG_IN_QUERYTARGETMODES* in, IDARG_OUT_QUERYTARGETMODES* out)
{
    out->TargetModeBufferOutputCount = count;
    if (in->TargetModeBufferInputCount < count) return STATUS_SUCCESS;
    for (UINT i = 0; i < count; ++i) {
        auto& mode = in->pTargetModes[i];
        mode = {};
        mode.Size = sizeof(mode);
        mode.TargetVideoSignalInfo.targetVideoSignalInfo = signal(i, true);
    }
    return STATUS_SUCCESS;
}
