// Tide native launcher.
//
// The shipped Tide.exe is this small native (no .NET) launcher with
// the managed Tide executable appended as an overlay:
//
//   [launcher PE][managed Tide.exe payload][56-byte footer][Authenticode cert]
//
// Footer (little-endian, immediately before the certificate table
// when signed, otherwise at EOF):
//   char     magic[8]   "TIDEOVL1"
//   uint64_t offset     file offset of the payload
//   uint64_t length     payload length in bytes
//   uint8_t  sha256[32] SHA-256 of the payload
//
// On startup the launcher checks for the .NET 11 Desktop Runtime.
// If it is missing, a small dialog offers Cancel / Install; Install
// downloads the official runtime installer from a fixed aka.ms URL
// (showing download progress in the same dialog), verifies the
// Microsoft Authenticode signature, runs the installer, re-checks,
// and only then extracts and starts the managed Tide. Cancelling or
// any failure exits without starting Tide.
//
// The payload is extracted to
//   %TEMP%\Tide\Launcher\<first 16 hex chars of payload SHA-256>\Tide.exe
// (hash-verified cache reuse, atomic temp-file + rename), and the
// managed copy is started with TIDE_LAUNCHER_PATH set to this
// launcher's own path so install/update logic can treat the signed
// launcher as the distributable. Arguments are forwarded verbatim.
//
// Build (see README.md in this folder):
//   cl /O2 /MT /EHsc /DUNICODE /D_UNICODE TideLauncher.cpp version.res
//      /link /SUBSYSTEM:WINDOWS winhttp.lib wintrust.lib crypt32.lib
//      bcrypt.lib comctl32.lib shell32.lib advapi32.lib user32.lib
//      gdi32.lib kernel32.lib

#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <winhttp.h>
#include <wintrust.h>
#include <softpub.h>
#include <wincrypt.h>
#include <bcrypt.h>
#include <commctrl.h>
#include <shellapi.h>
#include <shlobj.h>

#include <atomic>
#include <cstdint>
#include <cstring>
#include <string>
#include <thread>
#include <vector>

#pragma comment(lib, "winhttp.lib")
#pragma comment(lib, "wintrust.lib")
#pragma comment(lib, "crypt32.lib")
#pragma comment(lib, "bcrypt.lib")
#pragma comment(lib, "comctl32.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "advapi32.lib")

namespace {

constexpr wchar_t kRuntimeUrlHost[] = L"aka.ms";
constexpr wchar_t kRuntimeUrlPath[] =
    L"/dotnet/11.0/windowsdesktop-runtime-win-x64.exe";
constexpr int kRequiredMajor = 11;
constexpr uint64_t kMaxInstallerBytes = 512ull * 1024 * 1024;
constexpr char kFooterMagic[8] = {'T', 'I', 'D', 'E', 'O', 'V', 'L', '1'};
constexpr size_t kFooterSize = 8 + 8 + 8 + 32;

std::wstring g_selfPath;

// ------------------------------------------------------------------
// small helpers
// ------------------------------------------------------------------

std::wstring GetSelfPath() {
    std::vector<wchar_t> buf(MAX_PATH);
    for (;;) {
        DWORD n = GetModuleFileNameW(nullptr, buf.data(),
                                     static_cast<DWORD>(buf.size()));
        if (n == 0) return L"";
        if (n < buf.size()) return std::wstring(buf.data(), n);
        buf.resize(buf.size() * 2);
    }
}

std::wstring GetEnv(const wchar_t* name) {
    DWORD n = GetEnvironmentVariableW(name, nullptr, 0);
    if (n == 0) return L"";
    std::vector<wchar_t> buf(n);
    DWORD got = GetEnvironmentVariableW(name, buf.data(), n);
    if (got == 0 || got >= n) return L"";
    return std::wstring(buf.data(), got);
}

bool DirectoryExists(const std::wstring& path) {
    DWORD attr = GetFileAttributesW(path.c_str());
    return attr != INVALID_FILE_ATTRIBUTES &&
           (attr & FILE_ATTRIBUTE_DIRECTORY) != 0;
}

bool EnsureDirectory(const std::wstring& path) {
    if (DirectoryExists(path)) return true;
    // Create each missing level; paths here are fixed and shallow.
    size_t pos = 0;
    while (pos < path.size()) {
        size_t next = path.find(L'\\', pos);
        std::wstring part = path.substr(0, next);
        if (part.size() > 2 && !DirectoryExists(part)) {
            if (!CreateDirectoryW(part.c_str(), nullptr) &&
                GetLastError() != ERROR_ALREADY_EXISTS)
                return false;
        }
        if (next == std::wstring::npos) break;
        pos = next + 1;
    }
    return DirectoryExists(path);
}

std::wstring TempDir() {
    wchar_t buf[MAX_PATH + 1] = {};
    DWORD n = GetTempPathW(MAX_PATH, buf);
    if (n == 0 || n > MAX_PATH) return L"";
    std::wstring dir(buf, n);
    while (!dir.empty() && dir.back() == L'\\') dir.pop_back();
    return dir;
}

bool ParseMajorVersion(const std::wstring& text, int& major) {
    if (text.empty()) return false;
    long value = 0;
    size_t i = 0;
    for (; i < text.size() && text[i] >= L'0' && text[i] <= L'9'; ++i) {
        value = value * 10 + (text[i] - L'0');
        if (value > 1000) return false;
    }
    if (i == 0) return false;
    major = static_cast<int>(value);
    return true;
}

// ------------------------------------------------------------------
// .NET 11 Desktop Runtime detection
// ------------------------------------------------------------------

bool RuntimePresentInProgramFiles() {
    std::wstring programFiles = GetEnv(L"ProgramFiles");
    if (programFiles.empty()) return false;
    std::wstring root = programFiles +
        L"\\dotnet\\shared\\Microsoft.WindowsDesktop.App";
    WIN32_FIND_DATAW fd{};
    HANDLE find = FindFirstFileW((root + L"\\*").c_str(), &fd);
    if (find == INVALID_HANDLE_VALUE) return false;
    bool found = false;
    do {
        if ((fd.dwFileAttributes & FILE_ATTRIBUTE_DIRECTORY) == 0) continue;
        int major = 0;
        if (ParseMajorVersion(fd.cFileName, major) &&
            major == kRequiredMajor) {
            found = true;
            break;
        }
    } while (FindNextFileW(find, &fd));
    FindClose(find);
    return found;
}

bool RuntimePresentInRegistry() {
    HKEY key = nullptr;
    const wchar_t* subKey =
        L"SOFTWARE\\dotnet\\Setup\\InstalledVersions\\x64\\sharedfx\\"
        L"Microsoft.WindowsDesktop.App";
    if (RegOpenKeyExW(HKEY_LOCAL_MACHINE, subKey, 0, KEY_READ, &key) !=
        ERROR_SUCCESS)
        return false;
    bool found = false;
    for (DWORD i = 0;; ++i) {
        wchar_t name[256] = {};
        DWORD nameLen = ARRAYSIZE(name);
        LSTATUS status =
            RegEnumValueW(key, i, name, &nameLen, nullptr, nullptr,
                          nullptr, nullptr);
        if (status == ERROR_NO_MORE_ITEMS) break;
        if (status != ERROR_SUCCESS) break;
        int major = 0;
        if (ParseMajorVersion(name, major) && major == kRequiredMajor) {
            found = true;
            break;
        }
    }
    RegCloseKey(key);
    return found;
}

bool RuntimePresent() {
    return RuntimePresentInProgramFiles() || RuntimePresentInRegistry();
}

// ------------------------------------------------------------------
// SHA-256 (BCrypt)
// ------------------------------------------------------------------

bool Sha256(const uint8_t* data, size_t length, uint8_t out[32]) {
    BCRYPT_ALG_HANDLE alg = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    bool ok = false;
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM,
                                    nullptr, 0) == 0 &&
        BCryptCreateHash(alg, &hash, nullptr, 0, nullptr, 0, 0) == 0 &&
        BCryptHashData(hash, const_cast<PUCHAR>(data),
                       static_cast<ULONG>(length), 0) == 0 &&
        BCryptFinishHash(hash, out, 32, 0) == 0) {
        ok = true;
    }
    if (hash) BCryptDestroyHash(hash);
    if (alg) BCryptCloseAlgorithmProvider(alg, 0);
    return ok;
}

bool Sha256File(const std::wstring& path, uint8_t out[32]) {
    HANDLE file = CreateFileW(path.c_str(), GENERIC_READ, FILE_SHARE_READ,
                              nullptr, OPEN_EXISTING,
                              FILE_ATTRIBUTE_NORMAL, nullptr);
    if (file == INVALID_HANDLE_VALUE) return false;
    BCRYPT_ALG_HANDLE alg = nullptr;
    BCRYPT_HASH_HANDLE hash = nullptr;
    bool ok = false;
    if (BCryptOpenAlgorithmProvider(&alg, BCRYPT_SHA256_ALGORITHM,
                                    nullptr, 0) == 0 &&
        BCryptCreateHash(alg, &hash, nullptr, 0, nullptr, 0, 0) == 0) {
        ok = true;
        std::vector<uint8_t> buf(1 << 20);
        for (;;) {
            DWORD read = 0;
            if (!ReadFile(file, buf.data(),
                          static_cast<DWORD>(buf.size()), &read, nullptr)) {
                ok = false;
                break;
            }
            if (read == 0) break;
            if (BCryptHashData(hash, buf.data(), read, 0) != 0) {
                ok = false;
                break;
            }
        }
        if (ok && BCryptFinishHash(hash, out, 32, 0) != 0) ok = false;
    }
    if (hash) BCryptDestroyHash(hash);
    if (alg) BCryptCloseAlgorithmProvider(alg, 0);
    CloseHandle(file);
    return ok;
}

std::wstring HexPrefix(const uint8_t hash[32], size_t hexChars) {
    static const wchar_t* digits = L"0123456789abcdef";
    std::wstring out;
    for (size_t i = 0; i < hexChars; ++i) {
        uint8_t byte = hash[i / 2];
        out += digits[(i % 2 == 0) ? (byte >> 4) : (byte & 0xF)];
    }
    return out;
}

// ------------------------------------------------------------------
// payload extraction
// ------------------------------------------------------------------

struct PayloadInfo {
    uint64_t offset = 0;
    uint64_t length = 0;
    uint8_t sha256[32] = {};
};

// The footer sits immediately before the Authenticode certificate
// table when the launcher is signed, otherwise at EOF. The PE
// security directory (data directory 4) holds the certificate
// table's file offset, which is where the signed content ends.
bool ReadPayloadInfo(HANDLE file, uint64_t fileSize, PayloadInfo& info) {
    auto readAt = [&](uint64_t offset, void* dest, DWORD count) -> bool {
        LARGE_INTEGER pos{};
        pos.QuadPart = static_cast<LONGLONG>(offset);
        if (!SetFilePointerEx(file, pos, nullptr, FILE_BEGIN)) return false;
        DWORD read = 0;
        return ReadFile(file, dest, count, &read, nullptr) && read == count;
    };

    if (fileSize < kFooterSize + 0x40) return false;

    uint16_t mz = 0;
    if (!readAt(0, &mz, 2) || mz != 0x5A4D) return false;
    int32_t peOffset = 0;
    if (!readAt(0x3C, &peOffset, 4) || peOffset < 0x40 ||
        static_cast<uint64_t>(peOffset) + 24 > fileSize)
        return false;
    uint32_t peSig = 0;
    if (!readAt(static_cast<uint64_t>(peOffset), &peSig, 4) ||
        peSig != 0x00004550)
        return false;
    // Optional header starts after signature (4) + COFF header (20).
    // PE32+ magic 0x20B: data directories start at +112 from the
    // optional header start; security directory is entry 4 (+32).
    uint64_t optStart = static_cast<uint64_t>(peOffset) + 24;
    uint16_t optMagic = 0;
    if (!readAt(optStart, &optMagic, 2) || optMagic != 0x20B) return false;
    uint32_t certOffset = 0;
    uint32_t certSize = 0;
    if (!readAt(optStart + 112 + 4 * 8, &certOffset, 4) ||
        !readAt(optStart + 112 + 4 * 8 + 4, &certSize, 4))
        return false;

    uint64_t contentEnd = fileSize;
    if (certOffset != 0 && certSize != 0 &&
        static_cast<uint64_t>(certOffset) < fileSize) {
        contentEnd = certOffset;
    }
    if (contentEnd < kFooterSize) return false;

    uint8_t footer[kFooterSize] = {};
    if (!readAt(contentEnd - kFooterSize, footer,
                static_cast<DWORD>(kFooterSize)))
        return false;
    if (memcmp(footer, kFooterMagic, 8) != 0) return false;
    memcpy(&info.offset, footer + 8, 8);
    memcpy(&info.length, footer + 16, 8);
    memcpy(info.sha256, footer + 24, 32);
    if (info.length == 0 ||
        info.offset > contentEnd - kFooterSize ||
        info.length != contentEnd - kFooterSize - info.offset)
        return false;
    return true;
}

bool ExtractPayload(std::wstring& innerPath, std::wstring& error) {
    HANDLE self = CreateFileW(g_selfPath.c_str(), GENERIC_READ,
                              FILE_SHARE_READ, nullptr, OPEN_EXISTING,
                              FILE_ATTRIBUTE_NORMAL, nullptr);
    if (self == INVALID_HANDLE_VALUE) {
        error = L"Tide 本体を開けませんでした。";
        return false;
    }
    LARGE_INTEGER size{};
    PayloadInfo info{};
    bool ok = GetFileSizeEx(self, &size) &&
              ReadPayloadInfo(self, static_cast<uint64_t>(size.QuadPart),
                              info);
    if (!ok) {
        CloseHandle(self);
        error = L"Tide 本体が見つかりませんでした（ファイルが壊れている可能性があります）。";
        return false;
    }

    std::wstring dir = TempDir() + L"\\Tide\\Launcher\\" +
                       HexPrefix(info.sha256, 16);
    innerPath = dir + L"\\Tide.exe";

    uint8_t existingHash[32] = {};
    if (Sha256File(innerPath, existingHash) &&
        memcmp(existingHash, info.sha256, 32) == 0) {
        CloseHandle(self);
        return true;  // verified cache hit
    }

    if (!EnsureDirectory(dir)) {
        CloseHandle(self);
        error = L"Tide 本体の展開先を作成できませんでした。";
        return false;
    }

    std::wstring tempPath = dir + L"\\Tide-" +
        std::to_wstring(GetCurrentProcessId()) + L".tmp";
    HANDLE out = CreateFileW(tempPath.c_str(), GENERIC_WRITE, 0, nullptr,
                             CREATE_ALWAYS, FILE_ATTRIBUTE_NORMAL, nullptr);
    if (out == INVALID_HANDLE_VALUE) {
        CloseHandle(self);
        error = L"Tide 本体を展開できませんでした。";
        return false;
    }

    LARGE_INTEGER pos{};
    pos.QuadPart = static_cast<LONGLONG>(info.offset);
    bool copyOk = SetFilePointerEx(self, pos, nullptr, FILE_BEGIN) != FALSE;
    uint64_t remaining = info.length;
    std::vector<uint8_t> buf(1 << 20);
    while (copyOk && remaining > 0) {
        DWORD want = static_cast<DWORD>(
            remaining < buf.size() ? remaining : buf.size());
        DWORD read = 0;
        if (!ReadFile(self, buf.data(), want, &read, nullptr) || read == 0) {
            copyOk = false;
            break;
        }
        DWORD written = 0;
        if (!WriteFile(out, buf.data(), read, &written, nullptr) ||
            written != read) {
            copyOk = false;
            break;
        }
        remaining -= read;
    }
    CloseHandle(out);
    CloseHandle(self);

    uint8_t writtenHash[32] = {};
    if (!copyOk || !Sha256File(tempPath, writtenHash) ||
        memcmp(writtenHash, info.sha256, 32) != 0) {
        DeleteFileW(tempPath.c_str());
        error = L"Tide 本体の展開に失敗しました（ハッシュ不一致）。";
        return false;
    }

    if (!MoveFileExW(tempPath.c_str(), innerPath.c_str(),
                     MOVEFILE_REPLACE_EXISTING | MOVEFILE_WRITE_THROUGH)) {
        // Another launcher instance may have extracted (and be
        // running) the same payload; reuse it if it verifies.
        DeleteFileW(tempPath.c_str());
        uint8_t hash[32] = {};
        if (Sha256File(innerPath, hash) &&
            memcmp(hash, info.sha256, 32) == 0)
            return true;
        error = L"Tide 本体を配置できませんでした。";
        return false;
    }
    return true;
}

std::wstring QuoteArg(const std::wstring& arg) {
    if (!arg.empty() &&
        arg.find_first_of(L" \t\"") == std::wstring::npos)
        return arg;
    std::wstring out = L"\"";
    size_t backslashes = 0;
    for (wchar_t c : arg) {
        if (c == L'\\') {
            ++backslashes;
            continue;
        }
        if (c == L'"') {
            out.append(backslashes * 2 + 1, L'\\');
            out += L'"';
        } else {
            out.append(backslashes, L'\\');
            out += c;
        }
        backslashes = 0;
    }
    out.append(backslashes * 2, L'\\');
    out += L'"';
    return out;
}

bool LaunchInner(const std::wstring& innerPath) {
    SetEnvironmentVariableW(L"TIDE_LAUNCHER_PATH", g_selfPath.c_str());

    int argc = 0;
    LPWSTR* argv = CommandLineToArgvW(GetCommandLineW(), &argc);
    std::wstring commandLine = QuoteArg(innerPath);
    if (argv) {
        for (int i = 1; i < argc; ++i) {
            commandLine += L' ';
            commandLine += QuoteArg(argv[i]);
        }
        LocalFree(argv);
    }

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    std::vector<wchar_t> mutableCmd(commandLine.begin(), commandLine.end());
    mutableCmd.push_back(L'\0');
    if (!CreateProcessW(innerPath.c_str(), mutableCmd.data(), nullptr,
                        nullptr, FALSE, 0, nullptr, nullptr, &si, &pi)) {
        MessageBoxW(nullptr, L"Tide を起動できませんでした。", L"Tide",
                    MB_OK | MB_ICONERROR);
        return false;
    }
    CloseHandle(pi.hThread);
    CloseHandle(pi.hProcess);
    return true;
}

bool ExtractAndLaunch() {
    std::wstring innerPath, error;
    if (!ExtractPayload(innerPath, error)) {
        MessageBoxW(nullptr, error.c_str(), L"Tide", MB_OK | MB_ICONERROR);
        return false;
    }
    return LaunchInner(innerPath);
}

// ------------------------------------------------------------------
// Microsoft signature verification for the downloaded installer
// ------------------------------------------------------------------

bool VerifyMicrosoftSignature(const std::wstring& path) {
    WINTRUST_FILE_INFO fileInfo{};
    fileInfo.cbStruct = sizeof(fileInfo);
    fileInfo.pcwszFilePath = path.c_str();

    WINTRUST_DATA trust{};
    trust.cbStruct = sizeof(trust);
    trust.dwUIChoice = WTD_UI_NONE;
    trust.fdwRevocationChecks = WTD_REVOKE_NONE;
    trust.dwUnionChoice = WTD_CHOICE_FILE;
    trust.pFile = &fileInfo;
    trust.dwStateAction = WTD_STATEACTION_VERIFY;
    trust.dwProvFlags = WTD_SAFER_FLAG;

    GUID action = WINTRUST_ACTION_GENERIC_VERIFY_V2;
    LONG status = WinVerifyTrust(nullptr, &action, &trust);
    trust.dwStateAction = WTD_STATEACTION_CLOSE;
    WinVerifyTrust(nullptr, &action, &trust);
    if (status != ERROR_SUCCESS) return false;

    // The signature is valid and chains to a trusted root; also
    // require the signer subject to name Microsoft so a validly
    // signed installer from someone else is never run.
    HCERTSTORE store = nullptr;
    HCRYPTMSG msg = nullptr;
    if (!CryptQueryObject(CERT_QUERY_OBJECT_FILE, path.c_str(),
                          CERT_QUERY_CONTENT_FLAG_PKCS7_SIGNED_EMBED,
                          CERT_QUERY_FORMAT_FLAG_BINARY, 0, nullptr,
                          nullptr, nullptr, &store, &msg, nullptr))
        return false;

    bool microsoft = false;
    DWORD signerInfoSize = 0;
    if (CryptMsgGetParam(msg, CMSG_SIGNER_INFO_PARAM, 0, nullptr,
                         &signerInfoSize)) {
        std::vector<uint8_t> signerInfo(signerInfoSize);
        if (CryptMsgGetParam(msg, CMSG_SIGNER_INFO_PARAM, 0,
                             signerInfo.data(), &signerInfoSize)) {
            auto* info =
                reinterpret_cast<CMSG_SIGNER_INFO*>(signerInfo.data());
            CERT_INFO certInfo{};
            certInfo.Issuer = info->Issuer;
            certInfo.SerialNumber = info->SerialNumber;
            PCCERT_CONTEXT cert = CertFindCertificateInStore(
                store, X509_ASN_ENCODING | PKCS_7_ASN_ENCODING, 0,
                CERT_FIND_SUBJECT_CERT, &certInfo, nullptr);
            if (cert) {
                wchar_t subject[512] = {};
                DWORD len = CertGetNameStringW(
                    cert, CERT_NAME_SIMPLE_DISPLAY_TYPE, 0, nullptr,
                    subject, ARRAYSIZE(subject));
                if (len > 1 &&
                    wcsstr(subject, L"Microsoft") != nullptr)
                    microsoft = true;
                CertFreeCertificateContext(cert);
            }
        }
    }
    if (msg) CryptMsgClose(msg);
    if (store) CertCloseStore(store, 0);
    return microsoft;
}

// ------------------------------------------------------------------
// runtime install dialog (prompt + download progress + install)
// ------------------------------------------------------------------

constexpr UINT WM_APP_PROGRESS = WM_APP + 1;   // wParam: percent or -1
constexpr UINT WM_APP_STATUS = WM_APP + 2;     // lParam: wchar_t* (owned)
constexpr UINT WM_APP_FINISHED = WM_APP + 3;   // wParam: 1 ok / 0 failed

enum ControlId {
    IDC_LABEL = 1001,
    IDC_PROGRESS = 1002,
    IDC_STATUS = 1003,
    IDC_CANCEL = 1004,
    IDC_INSTALL = 1005,
};

struct DialogState {
    HWND hwnd = nullptr;
    HWND label = nullptr;
    HWND progress = nullptr;
    HWND status = nullptr;
    HWND cancelButton = nullptr;
    HWND installButton = nullptr;
    HFONT font = nullptr;
    std::atomic<bool> cancelRequested{false};
    std::atomic<bool> workerRunning{false};
    std::atomic<bool> installing{false};
    HINTERNET request = nullptr;  // closed by Cancel to abort download
    bool success = false;
};

DialogState g_dialog;

void PostStatus(const std::wstring& text) {
    auto* copy = new std::wstring(text);
    if (!PostMessageW(g_dialog.hwnd, WM_APP_STATUS, 0,
                      reinterpret_cast<LPARAM>(copy)))
        delete copy;
}

std::wstring FormatMb(uint64_t bytes) {
    wchar_t buf[64] = {};
    swprintf_s(buf, L"%.1f MB",
               static_cast<double>(bytes) / (1024.0 * 1024.0));
    return buf;
}

// Runs on the worker thread. Returns true when the runtime is
// present afterwards.
bool DownloadAndInstallRuntime() {
    std::wstring dir = TempDir() + L"\\Tide\\Runtime";
    if (!EnsureDirectory(dir)) {
        PostStatus(L"ダウンロード先を作成できませんでした。");
        return false;
    }
    std::wstring tempPath = dir + L"\\windowsdesktop-runtime-11-" +
        std::to_wstring(GetCurrentProcessId()) + L".tmp";
    std::wstring installerPath = dir + L"\\windowsdesktop-runtime-11-" +
        std::to_wstring(GetCurrentProcessId()) + L".exe";

    HINTERNET session = WinHttpOpen(L"TideLauncher/1.0",
                                    WINHTTP_ACCESS_TYPE_AUTOMATIC_PROXY,
                                    WINHTTP_NO_PROXY_NAME,
                                    WINHTTP_NO_PROXY_BYPASS, 0);
    if (!session) {
        PostStatus(L"ダウンロードを開始できませんでした。");
        return false;
    }
    WinHttpSetTimeouts(session, 10000, 10000, 10000, 30000);

    HINTERNET connect = WinHttpConnect(session, kRuntimeUrlHost,
                                       INTERNET_DEFAULT_HTTPS_PORT, 0);
    HINTERNET request = nullptr;
    if (connect) {
        request = WinHttpOpenRequest(
            connect, L"GET", kRuntimeUrlPath, nullptr, WINHTTP_NO_REFERER,
            WINHTTP_DEFAULT_ACCEPT_TYPES, WINHTTP_FLAG_SECURE);
    }
    if (!request) {
        if (connect) WinHttpCloseHandle(connect);
        WinHttpCloseHandle(session);
        PostStatus(L"ダウンロードを開始できませんでした。");
        return false;
    }
    DWORD redirectPolicy = WINHTTP_OPTION_REDIRECT_POLICY_DISALLOW_HTTPS_TO_HTTP;
    WinHttpSetOption(request, WINHTTP_OPTION_REDIRECT_POLICY,
                     &redirectPolicy, sizeof(redirectPolicy));
    g_dialog.request = request;

    bool downloaded = false;
    uint64_t total = 0;
    if (WinHttpSendRequest(request, WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                           WINHTTP_NO_REQUEST_DATA, 0, 0, 0) &&
        WinHttpReceiveResponse(request, nullptr)) {
        DWORD statusCode = 0;
        DWORD statusSize = sizeof(statusCode);
        WinHttpQueryHeaders(request,
                            WINHTTP_QUERY_STATUS_CODE |
                                WINHTTP_QUERY_FLAG_NUMBER,
                            WINHTTP_HEADER_NAME_BY_INDEX, &statusCode,
                            &statusSize, WINHTTP_NO_HEADER_INDEX);
        DWORD64 contentLength = 0;
        DWORD lengthSize = sizeof(contentLength);
        if (WinHttpQueryHeaders(request,
                                WINHTTP_QUERY_CONTENT_LENGTH |
                                    WINHTTP_QUERY_FLAG_NUMBER64,
                                WINHTTP_HEADER_NAME_BY_INDEX,
                                &contentLength, &lengthSize,
                                WINHTTP_NO_HEADER_INDEX))
            total = contentLength;

        if (statusCode == 200) {
            HANDLE out = CreateFileW(tempPath.c_str(), GENERIC_WRITE, 0,
                                     nullptr, CREATE_ALWAYS,
                                     FILE_ATTRIBUTE_NORMAL, nullptr);
            if (out != INVALID_HANDLE_VALUE) {
                downloaded = true;
                uint64_t received = 0;
                int lastPercent = -1;
                std::vector<uint8_t> buf(64 * 1024);
                for (;;) {
                    if (g_dialog.cancelRequested) {
                        downloaded = false;
                        break;
                    }
                    DWORD available = 0;
                    if (!WinHttpQueryDataAvailable(request, &available)) {
                        downloaded = false;
                        break;
                    }
                    if (available == 0) break;
                    DWORD want = available < buf.size()
                                     ? available
                                     : static_cast<DWORD>(buf.size());
                    DWORD read = 0;
                    if (!WinHttpReadData(request, buf.data(), want,
                                         &read) ||
                        read == 0) {
                        downloaded = false;
                        break;
                    }
                    DWORD written = 0;
                    if (!WriteFile(out, buf.data(), read, &written,
                                   nullptr) ||
                        written != read) {
                        downloaded = false;
                        break;
                    }
                    received += read;
                    if (received > kMaxInstallerBytes) {
                        downloaded = false;
                        break;
                    }
                    int percent = total > 0
                        ? static_cast<int>(received * 100 / total)
                        : -1;
                    if (percent != lastPercent) {
                        lastPercent = percent;
                        PostMessageW(g_dialog.hwnd, WM_APP_PROGRESS,
                                     static_cast<WPARAM>(percent), 0);
                        PostStatus(total > 0
                            ? L"ダウンロード中… " + FormatMb(received) +
                                  L" / " + FormatMb(total) + L"（" +
                                  std::to_wstring(percent) + L"%）"
                            : L"ダウンロード中… " + FormatMb(received));
                    }
                }
                CloseHandle(out);
                if (downloaded && total > 0 && received != total)
                    downloaded = false;
            }
        }
    }

    g_dialog.request = nullptr;
    WinHttpCloseHandle(request);
    WinHttpCloseHandle(connect);
    WinHttpCloseHandle(session);

    if (g_dialog.cancelRequested) {
        DeleteFileW(tempPath.c_str());
        return false;
    }
    if (!downloaded) {
        DeleteFileW(tempPath.c_str());
        PostStatus(L"ダウンロードに失敗しました。ネットワークを確認して、もう一度お試しください。");
        return false;
    }
    DeleteFileW(installerPath.c_str());
    if (!MoveFileExW(tempPath.c_str(), installerPath.c_str(),
                     MOVEFILE_REPLACE_EXISTING)) {
        DeleteFileW(tempPath.c_str());
        PostStatus(L"ダウンロードしたファイルを用意できませんでした。");
        return false;
    }

    PostStatus(L"署名を確認しています…");
    if (!VerifyMicrosoftSignature(installerPath)) {
        DeleteFileW(installerPath.c_str());
        PostStatus(L"ダウンロードしたインストーラーの Microsoft 署名を確認できなかったため、実行しませんでした。");
        return false;
    }

    PostStatus(L".NET 11 Desktop Runtime をインストールしています…");
    g_dialog.installing = true;
    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    std::wstring commandLine = QuoteArg(installerPath);
    std::vector<wchar_t> mutableCmd(commandLine.begin(), commandLine.end());
    mutableCmd.push_back(L'\0');
    bool started = CreateProcessW(installerPath.c_str(),
                                  mutableCmd.data(), nullptr, nullptr,
                                  FALSE, 0, nullptr, nullptr, &si,
                                  &pi) != FALSE;
    DWORD exitCode = 0;
    if (started) {
        WaitForSingleObject(pi.hProcess, INFINITE);
        GetExitCodeProcess(pi.hProcess, &exitCode);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
    }
    g_dialog.installing = false;
    DeleteFileW(installerPath.c_str());

    if (!started) {
        PostStatus(L"インストーラーを起動できませんでした。");
        return false;
    }
    if (RuntimePresent()) return true;
    if (exitCode == 3010) {
        PostStatus(L"インストールは完了しましたが、再起動が必要です。再起動後にもう一度 Tide を起動してください。");
    } else if (exitCode == 1602) {
        PostStatus(L"インストールがキャンセルされました。");
    } else {
        PostStatus(L"インストールが完了しませんでした（終了コード " +
                   std::to_wstring(exitCode) + L"）。");
    }
    return false;
}

void WorkerThread() {
    bool ok = DownloadAndInstallRuntime();
    g_dialog.workerRunning = false;
    PostMessageW(g_dialog.hwnd, WM_APP_FINISHED, ok ? 1 : 0, 0);
}

void SetDialogBusy(bool busy) {
    EnableWindow(g_dialog.installButton, !busy);
    ShowWindow(g_dialog.progress, busy ? SW_SHOW : SW_HIDE);
    if (busy) {
        SendMessageW(g_dialog.progress, PBM_SETPOS, 0, 0);
    }
}

LRESULT CALLBACK DialogProc(HWND hwnd, UINT msg, WPARAM wParam,
                            LPARAM lParam) {
    switch (msg) {
    case WM_COMMAND:
        if (LOWORD(wParam) == IDC_INSTALL &&
            !g_dialog.workerRunning) {
            g_dialog.cancelRequested = false;
            g_dialog.workerRunning = true;
            SetDialogBusy(true);
            PostStatus(L"ダウンロード中…");
            std::thread(WorkerThread).detach();
            return 0;
        }
        if (LOWORD(wParam) == IDC_CANCEL) {
            if (g_dialog.installing) return 0;  // installer is running
            if (g_dialog.workerRunning) {
                g_dialog.cancelRequested = true;
                if (g_dialog.request)
                    WinHttpCloseHandle(g_dialog.request);
                PostStatus(L"キャンセルしています…");
                EnableWindow(g_dialog.cancelButton, FALSE);
                return 0;
            }
            DestroyWindow(hwnd);
            return 0;
        }
        break;
    case WM_APP_PROGRESS: {
        int percent = static_cast<int>(wParam);
        if (percent >= 0) {
            LONG_PTR style = GetWindowLongPtrW(g_dialog.progress, GWL_STYLE);
            SetWindowLongPtrW(g_dialog.progress, GWL_STYLE,
                              style & ~PBS_MARQUEE);
            SendMessageW(g_dialog.progress, PBM_SETMARQUEE, FALSE, 0);
            SendMessageW(g_dialog.progress, PBM_SETPOS, percent, 0);
        } else {
            LONG_PTR style = GetWindowLongPtrW(g_dialog.progress, GWL_STYLE);
            SetWindowLongPtrW(g_dialog.progress, GWL_STYLE,
                              style | PBS_MARQUEE);
            SendMessageW(g_dialog.progress, PBM_SETMARQUEE, TRUE, 30);
        }
        return 0;
    }
    case WM_APP_STATUS: {
        auto* text = reinterpret_cast<std::wstring*>(lParam);
        SetWindowTextW(g_dialog.status, text->c_str());
        delete text;
        return 0;
    }
    case WM_APP_FINISHED:
        if (wParam == 1) {
            g_dialog.success = true;
            DestroyWindow(hwnd);
        } else {
            SetDialogBusy(false);
            EnableWindow(g_dialog.cancelButton, TRUE);
            if (g_dialog.cancelRequested)
                SetWindowTextW(g_dialog.status,
                               L"キャンセルしました。");
        }
        return 0;
    case WM_CLOSE:
        if (g_dialog.installing) return 0;
        if (g_dialog.workerRunning) {
            // Treat the close box like Cancel while downloading.
            SendMessageW(hwnd, WM_COMMAND, IDC_CANCEL, 0);
            return 0;
        }
        DestroyWindow(hwnd);
        return 0;
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(hwnd, msg, wParam, lParam);
}

bool ShowRuntimeDialog() {
    INITCOMMONCONTROLSEX icc{};
    icc.dwSize = sizeof(icc);
    icc.dwICC = ICC_PROGRESS_CLASS;
    InitCommonControlsEx(&icc);

    HINSTANCE instance = GetModuleHandleW(nullptr);
    WNDCLASSW wc{};
    wc.lpfnWndProc = DialogProc;
    wc.hInstance = instance;
    wc.hCursor = LoadCursorW(nullptr, IDC_ARROW);
    wc.hbrBackground = reinterpret_cast<HBRUSH>(COLOR_WINDOW + 1);
    wc.lpszClassName = L"TideRuntimeDialog";
    wc.hIcon = LoadIconW(instance, MAKEINTRESOURCEW(1));
    RegisterClassW(&wc);

    UINT dpi = GetDpiForSystem();
    auto scale = [dpi](int value) { return MulDiv(value, dpi, 96); };

    const int width = scale(440);
    const int height = scale(224);
    RECT work{};
    SystemParametersInfoW(SPI_GETWORKAREA, 0, &work, 0);
    int x = work.left + ((work.right - work.left) - width) / 2;
    int y = work.top + ((work.bottom - work.top) - height) / 2;

    HWND hwnd = CreateWindowExW(
        WS_EX_DLGMODALFRAME, wc.lpszClassName, L"Tide",
        WS_POPUP | WS_CAPTION | WS_SYSMENU, x, y, width, height, nullptr,
        nullptr, instance, nullptr);
    if (!hwnd) return false;
    g_dialog.hwnd = hwnd;

    NONCLIENTMETRICSW ncm{};
    ncm.cbSize = sizeof(ncm);
    SystemParametersInfoW(SPI_GETNONCLIENTMETRICS, sizeof(ncm), &ncm, 0);
    g_dialog.font = CreateFontIndirectW(&ncm.lfMessageFont);

    const int margin = scale(16);
    const int clientWidth = width - margin * 2;
    auto makeControl = [&](const wchar_t* cls, const wchar_t* text,
                           DWORD style, int cx, int cy, int cw, int ch,
                           int id) {
        HWND control = CreateWindowExW(
            0, cls, text, WS_CHILD | WS_VISIBLE | style, cx, cy, cw, ch,
            hwnd, reinterpret_cast<HMENU>(static_cast<INT_PTR>(id)),
            instance, nullptr);
        SendMessageW(control, WM_SETFONT,
                     reinterpret_cast<WPARAM>(g_dialog.font), TRUE);
        return control;
    };

    g_dialog.label = makeControl(
        L"STATIC",
        L".NET 11 Desktop Runtimeを導入してください。\n"
        L"Tide の実行には .NET 11 Desktop Runtime が必要です。",
        SS_LEFT, margin, margin, clientWidth, scale(44), IDC_LABEL);
    g_dialog.progress = makeControl(
        PROGRESS_CLASSW, L"", PBS_SMOOTH, margin, margin + scale(52),
        clientWidth, scale(16), IDC_PROGRESS);
    SendMessageW(g_dialog.progress, PBM_SETRANGE, 0,
                 MAKELPARAM(0, 100));
    ShowWindow(g_dialog.progress, SW_HIDE);
    g_dialog.status = makeControl(L"STATIC", L"", SS_LEFT, margin,
                                  margin + scale(76), clientWidth,
                                  scale(36), IDC_STATUS);

    const int buttonWidth = scale(104);
    const int buttonHeight = scale(30);
    const int buttonY = height - margin - buttonHeight - scale(28);
    g_dialog.cancelButton = makeControl(
        L"BUTTON", L"キャンセル", BS_PUSHBUTTON,
        width - margin - buttonWidth * 2 - scale(8), buttonY, buttonWidth,
        buttonHeight, IDC_CANCEL);
    g_dialog.installButton = makeControl(
        L"BUTTON", L"インストール", BS_DEFPUSHBUTTON,
        width - margin - buttonWidth, buttonY, buttonWidth, buttonHeight,
        IDC_INSTALL);
    SetFocus(g_dialog.installButton);

    ShowWindow(hwnd, SW_SHOW);
    UpdateWindow(hwnd);

    MSG msg{};
    while (GetMessageW(&msg, nullptr, 0, 0) > 0) {
        if (!IsDialogMessageW(hwnd, &msg)) {
            TranslateMessage(&msg);
            DispatchMessageW(&msg);
        }
    }
    if (g_dialog.font) DeleteObject(g_dialog.font);
    return g_dialog.success;
}

}  // namespace

int WINAPI wWinMain(HINSTANCE, HINSTANCE, PWSTR, int) {
    // Never load DLLs from the current directory / PATH: the
    // launcher may sit in Downloads next to untrusted files.
    SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_SYSTEM32);
    SetDllDirectoryW(L"");
    SetProcessDpiAwarenessContext(DPI_AWARENESS_CONTEXT_PER_MONITOR_AWARE_V2);

    g_selfPath = GetSelfPath();
    if (g_selfPath.empty()) return 1;

    if (!RuntimePresent()) {
        if (!ShowRuntimeDialog()) return 1;
        if (!RuntimePresent()) return 1;
    }
    return ExtractAndLaunch() ? 0 : 1;
}
