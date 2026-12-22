#pragma once

// The adapter provides one output. The request has no payload. Closing the
// requesting file handle removes the monitor, even if the client crashed.
inline constexpr GUID ultaxDisplayInterface =
    {0x2ab0986a, 0x21b0, 0x4f3e, {0x9d, 0xcc, 0xd9, 0xdd, 0x0b, 0xb5, 0x9f, 0x68}};
inline constexpr DWORD attachMonitor = CTL_CODE(FILE_DEVICE_UNKNOWN, 0x901, METHOD_BUFFERED, FILE_WRITE_ACCESS);
inline constexpr GUID ultaxMonitorContainer =
    {0xe95e5d31, 0x93a6, 0x4410, {0xa6, 0x4c, 0x91, 0xf5, 0xc2, 0x1b, 0xb8, 0x02}};
