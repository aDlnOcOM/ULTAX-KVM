#include "../src/driver/modes.h"
#include <cstdio>

int main()
{
    IDARG_IN_GETDEFAULTDESCRIPTIONMODES input{};
    IDARG_OUT_GETDEFAULTDESCRIPTIONMODES result{};
    IDARG_IN_QUERYTARGETMODES request{};
    IDARG_OUT_QUERYTARGETMODES reply{};
    if (!NT_SUCCESS(modes(nullptr, &input, &result)) || !NT_SUCCESS(targets(nullptr, &request, &reply)) ||
        result.DefaultMonitorModeBufferOutputCount != 3 || reply.TargetModeBufferOutputCount != 3) return 1;

    IDDCX_MONITOR_MODE monitors[3]{};
    IDDCX_TARGET_MODE outputs[3]{};
    input.pDefaultMonitorModes = monitors;
    request.pTargetModes = outputs;
    input.DefaultMonitorModeBufferInputCount = request.TargetModeBufferInputCount = 1;
    if (modes(nullptr, &input, &result) != STATUS_BUFFER_TOO_SMALL ||
        !NT_SUCCESS(targets(nullptr, &request, &reply)) || monitors[0].Size || outputs[0].Size) return 2;

    input.DefaultMonitorModeBufferInputCount = request.TargetModeBufferInputCount = 3;
    if (!NT_SUCCESS(modes(nullptr, &input, &result)) || !NT_SUCCESS(targets(nullptr, &request, &reply)) ||
        result.PreferredMonitorModeIdx != 0) return 3;
    const UINT widths[] = {1920,1600,1280};
    const UINT heights[] = {1080,900,720};
    for (unsigned i = 0; i < 3; i++) {
        auto& screen = monitors[i].MonitorVideoSignalInfo;
        auto& output = outputs[i].TargetVideoSignalInfo.targetVideoSignalInfo;
        if (screen.activeSize.cx != widths[i] || screen.activeSize.cy != heights[i] ||
            output.activeSize.cx != widths[i] || output.activeSize.cy != heights[i] ||
            screen.pixelRate != 60ull * widths[i] * heights[i] || screen.pixelRate != output.pixelRate ||
            output.vSyncFreq.Numerator != 60 || output.vSyncFreq.Denominator != 1 ||
            screen.AdditionalSignalInfo.vSyncFreqDivider != 0 || output.AdditionalSignalInfo.vSyncFreqDivider != 1)
            return 4;
    }
    std::puts("PASS IddCx mode counts, small buffers and 1080p/900p/720p at 60 Hz");
    return 0;
}
