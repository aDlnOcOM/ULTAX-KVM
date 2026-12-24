// Run from a sibling directory. Derive the target from the live parent
// process and wait for its confirmation over a redirected pipe.
#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <filesystem>
#include <string>
#include <cstdio>
#include <cstring>
#include <cwchar>

namespace fs = std::filesystem;

namespace {
struct Handle {
    HANDLE value;
    ~Handle() { if (value) CloseHandle(value); }
};

bool directory(const fs::path& path) {
    const DWORD flags = GetFileAttributesW(path.c_str());
    return flags != INVALID_FILE_ATTRIBUTES && (flags & FILE_ATTRIBUTE_DIRECTORY) &&
           !(flags & FILE_ATTRIBUTE_REPARSE_POINT);
}

bool package(const fs::path& root) {
    return directory(root) && fs::is_regular_file(root / L"ULTAXKVM.exe") &&
        fs::is_regular_file(root / L"ULTAXKVM.dll") && fs::is_regular_file(root / L"UltaxUpdate.exe") &&
        fs::is_regular_file(root / L"docs" / L"package-files.txt");
}

bool relocate(const fs::path& source, const fs::path& destination) {
    for (int i = 0; i < 35; ++i) {
        if (MoveFileExW(source.c_str(), destination.c_str(), MOVEFILE_WRITE_THROUGH)) return true;
        const auto error = GetLastError();
        if (error != ERROR_ACCESS_DENIED && error != ERROR_SHARING_VIOLATION) break;
        Sleep(100);
    }
    return false;
}

bool start(const fs::path& root) {
    STARTUPINFOW setup{};
    setup.cb = sizeof(setup);
    PROCESS_INFORMATION child{};
    const auto app = root / L"ULTAXKVM.exe";
    if (!CreateProcessW(app.c_str(), nullptr, nullptr, nullptr, FALSE, 0, nullptr,
                        root.c_str(), &setup, &child)) return false;
    CloseHandle(child.hThread);
    CloseHandle(child.hProcess);
    return true;
}

int run(int argc, wchar_t** args) {
    if (argc != 3 || (std::wcscmp(args[2], L"restart") && std::wcscmp(args[2], L"exit"))) return 1;
    const bool restart = !std::wcscmp(args[2], L"restart");
    wchar_t* end{};
    const DWORD pid = std::wcstoul(args[1], &end, 10);
    if (!pid || !end || *end || GetFileType(GetStdHandle(STD_INPUT_HANDLE)) != FILE_TYPE_PIPE) return 2;
    Handle parent{OpenProcess(SYNCHRONIZE | PROCESS_QUERY_LIMITED_INFORMATION, FALSE, pid)};
    wchar_t image[32768]{};
    DWORD length = 32768;
    if (!parent.value || !QueryFullProcessImageNameW(parent.value, 0, image, &length)) return 3;
    fs::path executable(image);
    if (_wcsicmp(executable.filename().c_str(), L"ULTAXKVM.exe")) return 4;
    const auto current = executable.parent_path();
    const auto work = fs::current_path();
    const auto next = work / L"ULTAXKVM";
    const auto backup = work / L"previous";
    if (!work.filename().wstring().starts_with(L".ULTAX-update-") || !directory(work) ||
        current == work || current == current.root_path() || !fs::equivalent(work.parent_path(), current.parent_path()) ||
        !package(current) || !package(next) || fs::exists(backup)) return 5;

    std::puts("ready");
    std::fflush(stdout);
    char command[32]{};
    if (!std::fgets(command, sizeof(command), stdin) || std::strcmp(command, "commit\n")) return 6;
    if (WaitForSingleObject(parent.value, 120000) != WAIT_OBJECT_0) return 7;
    if (!package(current) || !package(next)) return 8;
    if (!relocate(current, backup)) {
        if (restart) start(current);
        return 9;
    }
    if (!relocate(next, current)) {
        if (!relocate(backup, current)) return 10;
        if (restart) start(current);
        return 11;
    }
    if (!restart || start(current)) return 0;
    if (!relocate(current, next) || !relocate(backup, current)) return 12;
    start(current);
    return 13;
}
}

int wmain(int argc, wchar_t** args) {
    try { return run(argc, args); }
    catch (...) { return 14; }
}
