#include "../src/driver/modes.h"
#include <cstdio>

int main()
{
    IDARG_IN_GETDEFAULTDESCRIPTIONMODES input{};
    IDARG_OUT_GETDEFAULTDESCRIPTIONMODES result{};
    IDARG_IN_QUERYTARGETMODES request{};
    IDARG_OUT_QUERYTARGETMODES reply{};
    if (!NT_SUCCESS(modes(nullptr, &input, &result)) || !NT_SUCCESS(targets(nullptr, &request, &reply)) ||
        result.DefaultMonitorModeBufferOutputCount != 5 || reply.TargetModeBufferOutputCount != 5) return 1;

    IDDCX_MONITOR_MODE monitors[5]{};
    IDDCX_TARGET_MODE outputs[5]{};
    input.pDefaultMonitorModes = monitors;
    request.pTargetModes = outputs;
    input.DefaultMonitorModeBufferInputCount = request.TargetModeBufferInputCount = 1;
    if (modes(nullptr, &input, &result) != STATUS_BUFFER_TOO_SMALL ||
        !NT_SUCCESS(targets(nullptr, &request, &reply)) || monitors[0].Size || outputs[0].Size) return 2;

    input.DefaultMonitorModeBufferInputCount = request.TargetModeBufferInputCount = 5;
    if (!NT_SUCCESS(modes(nullptr, &input, &result)) || !NT_SUCCESS(targets(nullptr, &request, &reply)) ||
        result.PreferredMonitorModeIdx != 0) return 3;
    const UINT widths[] = {1920,1600,1280,2560,3840};
    const UINT heights[] = {1080,900,720,1440,2160};
    for (unsigned i = 0; i < 5; i++) {
        const UINT hz = i == 4 ? 30 : 60;
        auto& screen = monitors[i].MonitorVideoSignalInfo;
        auto& output = outputs[i].TargetVideoSignalInfo.targetVideoSignalInfo;
        if (screen.activeSize.cx != widths[i] || screen.activeSize.cy != heights[i] ||
            output.activeSize.cx != widths[i] || output.activeSize.cy != heights[i] ||
            screen.pixelRate != static_cast<UINT64>(hz) * widths[i] * heights[i] || screen.pixelRate != output.pixelRate ||
            output.vSyncFreq.Numerator != hz || output.vSyncFreq.Denominator != 1 ||
            screen.vSyncFreq.Numerator != hz || screen.vSyncFreq.Denominator != 1 ||
            screen.hSyncFreq.Numerator != hz * heights[i] || output.hSyncFreq.Numerator != hz * heights[i] ||
            screen.AdditionalSignalInfo.vSyncFreqDivider != 0 || output.AdditionalSignalInfo.vSyncFreqDivider != 1)
            return 4;
    }
    std::puts("PASS IddCx mode counts, small buffers, 720p/900p/1080p/1440p at 60 Hz and 2160p at 30 Hz");
    return 0;
}
