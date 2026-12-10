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
//      gdi32.lib dwmapi.lib kernel32.lib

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
#include <dwmapi.h>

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
#pragma comment(lib, "dwmapi.lib")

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

    // signtool pads the signed content to an 8-byte boundary
    // before the certificate table, so up to 7 padding bytes can
    // sit between the footer and contentEnd. Scan that window.
    for (uint64_t pad = 0; pad < 16 && contentEnd - pad >= kFooterSize;
         ++pad) {
        uint64_t footerPos = contentEnd - pad - kFooterSize;
        uint8_t footer[kFooterSize] = {};
        if (!readAt(footerPos, footer, static_cast<DWORD>(kFooterSize)))
            return false;
        if (memcmp(footer, kFooterMagic, 8) != 0) continue;
        memcpy(&info.offset, footer + 8, 8);
        memcpy(&info.length, footer + 16, 8);
        memcpy(info.sha256, footer + 24, 32);
        if (info.length == 0 || info.offset > footerPos ||
            info.length != footerPos - info.offset)
            return false;
        return true;
    }
    return false;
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
    if (status != ERROR_SUCCESS) {
        wchar_t debug[128] = {};
        swprintf_s(debug, L"TideLauncher: WinVerifyTrust status 0x%08lX\n",
                   static_cast<unsigned long>(status));
        OutputDebugStringW(debug);
        return false;
    }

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
                // Require the signer Organization to be Microsoft.
                // CERT_NAME_SIMPLE_DISPLAY_TYPE returns the CN,
                // which for the .NET installer is just ".NET"
                // (subject: O=Microsoft Corporation, CN=.NET), so
                // read the Organization attribute (OID 2.5.4.10)
                // explicitly instead.
                wchar_t organization[512] = {};
                DWORD orgLen = CertGetNameStringW(
                    cert, CERT_NAME_ATTR_TYPE, 0,
                    const_cast<char*>(szOID_ORGANIZATION_NAME),
                    organization, ARRAYSIZE(organization));
                // Also require CN to be exactly ".NET" so only
                // Microsoft's .NET installer passes, not any other
                // Microsoft-signed binary.
                wchar_t commonName[512] = {};
                DWORD cnLen = CertGetNameStringW(
                    cert, CERT_NAME_ATTR_TYPE, 0,
                    const_cast<char*>(szOID_COMMON_NAME),
                    commonName, ARRAYSIZE(commonName));
                wchar_t debug[1024] = {};
                swprintf_s(debug,
                           L"TideLauncher: signer CN \"%s\" O \"%s\"\n",
                           cnLen > 1 ? commonName : L"(none)",
                           orgLen > 1 ? organization : L"(none)");
                OutputDebugStringW(debug);
                if (orgLen > 1 && cnLen > 1 &&
                    wcscmp(organization, L"Microsoft Corporation") == 0 &&
                    wcscmp(commonName, L".NET") == 0)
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
    // Fluent rendering state (drawing only; no behaviour).
    HFONT titleFont = nullptr;
    HBRUSH bgBrush = nullptr;
    int dpi = 96;
    bool darkTheme = false;
    bool micaActive = false;
    COLORREF accent = RGB(0, 103, 192);
    COLORREF bgColor = RGB(243, 243, 243);
    COLORREF textColor = RGB(27, 27, 27);
    COLORREF subTextColor = RGB(93, 93, 93);
    COLORREF buttonFace = RGB(251, 251, 251);
    COLORREF buttonHover = RGB(245, 245, 245);
    COLORREF buttonPressed = RGB(237, 237, 237);
    COLORREF buttonBorder = RGB(209, 209, 209);
    COLORREF trackColor = RGB(219, 219, 219);
    COLORREF disabledFace = RGB(245, 245, 245);
    COLORREF disabledText = RGB(155, 155, 155);
    COLORREF disabledBorder = RGB(229, 229, 229);
    HWND hoverButton = nullptr;
    int progressPercent = 0;
    bool progressMarquee = false;
    int marqueePhase = 0;
    bool marqueeTimer = false;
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

// ------------------------------------------------------------------
// Fluent rendering for the dialog (drawing only; the download /
// cancel / install state machine above is untouched)
// ------------------------------------------------------------------

int DialogScale(int value) { return MulDiv(value, g_dialog.dpi, 96); }

COLORREF BlendColor(COLORREF from, COLORREF to, int percentTo) {
    auto channel = [percentTo](int a, int b) {
        return a + (b - a) * percentTo / 100;
    };
    return RGB(channel(GetRValue(from), GetRValue(to)),
               channel(GetGValue(from), GetGValue(to)),
               channel(GetBValue(from), GetBValue(to)));
}

void InitDialogTheme() {
    DWORD light = 1;
    DWORD size = sizeof(light);
    if (RegGetValueW(HKEY_CURRENT_USER,
                     L"Software\\Microsoft\\Windows\\CurrentVersion\\"
                     L"Themes\\Personalize",
                     L"AppsUseLightTheme", RRF_RT_REG_DWORD, nullptr,
                     &light, &size) == ERROR_SUCCESS)
        g_dialog.darkTheme = (light == 0);

    // AccentColor is stored ABGR (0xAABBGGRR).
    DWORD abgr = 0;
    size = sizeof(abgr);
    if (RegGetValueW(HKEY_CURRENT_USER,
                     L"Software\\Microsoft\\Windows\\DWM",
                     L"AccentColor", RRF_RT_REG_DWORD, nullptr, &abgr,
                     &size) == ERROR_SUCCESS &&
        (abgr & 0x00FFFFFF) != 0) {
        g_dialog.accent = RGB(abgr & 0xFF, (abgr >> 8) & 0xFF,
                              (abgr >> 16) & 0xFF);
    }

    if (g_dialog.darkTheme) {
        g_dialog.bgColor = RGB(32, 32, 32);
        g_dialog.textColor = RGB(255, 255, 255);
        g_dialog.subTextColor = RGB(200, 200, 200);
        g_dialog.buttonFace = RGB(45, 45, 45);
        g_dialog.buttonHover = RGB(50, 50, 50);
        g_dialog.buttonPressed = RGB(40, 40, 40);
        g_dialog.buttonBorder = RGB(61, 61, 61);
        g_dialog.trackColor = RGB(61, 61, 61);
        g_dialog.disabledFace = RGB(42, 42, 42);
        g_dialog.disabledText = RGB(118, 118, 118);
        g_dialog.disabledBorder = RGB(53, 53, 53);
    } else {
        g_dialog.bgColor = RGB(243, 243, 243);
        g_dialog.textColor = RGB(27, 27, 27);
        g_dialog.subTextColor = RGB(93, 93, 93);
        g_dialog.buttonFace = RGB(251, 251, 251);
        g_dialog.buttonHover = RGB(245, 245, 245);
        g_dialog.buttonPressed = RGB(237, 237, 237);
        g_dialog.buttonBorder = RGB(209, 209, 209);
        g_dialog.trackColor = RGB(219, 219, 219);
        g_dialog.disabledFace = RGB(245, 245, 245);
        g_dialog.disabledText = RGB(155, 155, 155);
        g_dialog.disabledBorder = RGB(229, 229, 229);
    }
    g_dialog.bgBrush = CreateSolidBrush(g_dialog.bgColor);
}

// Segoe UI Variable Text (Windows 11) first, then Yu Gothic UI,
// then Segoe UI. Existence is checked via the actual face name
// after selection because the font mapper substitutes silently.
// ANTIALIASED (grayscale) rather than ClearType so text stays
// clean over the Mica backdrop.
HFONT CreateFluentFont(int pixelHeight, int weight) {
    const wchar_t* faces[] = {L"Segoe UI Variable Text",
                              L"Yu Gothic UI", L"Segoe UI"};
    for (const wchar_t* face : faces) {
        LOGFONTW lf{};
        lf.lfHeight = -pixelHeight;
        lf.lfWeight = weight;
        lf.lfCharSet = DEFAULT_CHARSET;
        lf.lfQuality = ANTIALIASED_QUALITY;
        wcscpy_s(lf.lfFaceName, face);
        HFONT font = CreateFontIndirectW(&lf);
        if (!font) continue;
        HDC dc = GetDC(nullptr);
        HGDIOBJ old = SelectObject(dc, font);
        wchar_t actual[LF_FACESIZE] = {};
        GetTextFaceW(dc, LF_FACESIZE, actual);
        SelectObject(dc, old);
        ReleaseDC(nullptr, dc);
        if (lstrcmpiW(actual, face) == 0) return font;
        DeleteObject(font);
    }
    LOGFONTW lf{};
    lf.lfHeight = -pixelHeight;
    lf.lfWeight = weight;
    lf.lfCharSet = DEFAULT_CHARSET;
    lf.lfQuality = ANTIALIASED_QUALITY;
    wcscpy_s(lf.lfFaceName, L"Segoe UI");
    return CreateFontIndirectW(&lf);
}

// With the frame extended into the client area, black is what
// lets the Mica backdrop show through; otherwise paint the
// theme background colour.
void FillDialogBackground(HDC dc, const RECT& rect) {
    HBRUSH brush = g_dialog.micaActive
        ? static_cast<HBRUSH>(GetStockObject(BLACK_BRUSH))
        : g_dialog.bgBrush;
    FillRect(dc, &rect, brush ? brush
                               : reinterpret_cast<HBRUSH>(
                                     GetStockObject(WHITE_BRUSH)));
}

void DrawRoundRect(HDC dc, const RECT& rect, int radius,
                   COLORREF fill, COLORREF border, bool drawBorder) {
    HBRUSH brush = CreateSolidBrush(fill);
    HPEN pen = drawBorder ? CreatePen(PS_SOLID, 1, border)
                          : CreatePen(PS_NULL, 0, 0);
    HGDIOBJ oldBrush = SelectObject(dc, brush);
    HGDIOBJ oldPen = SelectObject(dc, pen);
    RoundRect(dc, rect.left, rect.top, rect.right, rect.bottom,
              radius * 2, radius * 2);
    SelectObject(dc, oldBrush);
    SelectObject(dc, oldPen);
    DeleteObject(brush);
    DeleteObject(pen);
}

std::wstring ControlText(HWND hwnd) {
    int length = GetWindowTextLengthW(hwnd);
    if (length <= 0) return L"";
    std::vector<wchar_t> buf(static_cast<size_t>(length) + 1);
    int got = GetWindowTextW(hwnd, buf.data(), length + 1);
    return std::wstring(buf.data(), got > 0 ? got : 0);
}

// Draws one owner-draw control double-buffered to avoid flicker
// (hover changes, marquee animation).
template <typename DrawFn>
void DrawItemBuffered(DRAWITEMSTRUCT* dis, DrawFn draw) {
    RECT rect = dis->rcItem;
    int width = rect.right - rect.left;
    int height = rect.bottom - rect.top;
    if (width <= 0 || height <= 0) return;
    HDC mem = CreateCompatibleDC(dis->hDC);
    HBITMAP bitmap = CreateCompatibleBitmap(dis->hDC, width, height);
    if (!mem || !bitmap) {
        if (bitmap) DeleteObject(bitmap);
        if (mem) DeleteDC(mem);
        RECT local{0, 0, width, height};
        draw(dis->hDC, local);
        return;
    }
    HGDIOBJ old = SelectObject(mem, bitmap);
    RECT local{0, 0, width, height};
    draw(mem, local);
    BitBlt(dis->hDC, rect.left, rect.top, width, height, mem, 0, 0,
           SRCCOPY);
    SelectObject(mem, old);
    DeleteObject(bitmap);
    DeleteDC(mem);
}

void DrawButtonItem(DRAWITEMSTRUCT* dis) {
    const bool primary = dis->CtlID == IDC_INSTALL;
    const bool disabled = (dis->itemState & ODS_DISABLED) != 0;
    const bool pressed = (dis->itemState & ODS_SELECTED) != 0;
    const bool hover = !disabled && g_dialog.hoverButton == dis->hwndItem;
    const bool focused = (dis->itemState & ODS_FOCUS) != 0;
    std::wstring text = ControlText(dis->hwndItem);

    DrawItemBuffered(dis, [&](HDC dc, const RECT& rect) {
        FillDialogBackground(dc, rect);
        COLORREF face;
        COLORREF border;
        COLORREF textColor;
        if (disabled) {
            face = g_dialog.disabledFace;
            border = g_dialog.disabledBorder;
            textColor = g_dialog.disabledText;
        } else if (primary) {
            face = pressed
                ? BlendColor(g_dialog.accent, RGB(0, 0, 0), 14)
                : hover ? BlendColor(g_dialog.accent,
                                     RGB(255, 255, 255), 12)
                        : g_dialog.accent;
            border = face;
            int luminance = (299 * GetRValue(g_dialog.accent) +
                             587 * GetGValue(g_dialog.accent) +
                             114 * GetBValue(g_dialog.accent)) / 1000;
            textColor = luminance > 160 ? RGB(0, 0, 0)
                                        : RGB(255, 255, 255);
        } else {
            face = pressed ? g_dialog.buttonPressed
                           : hover ? g_dialog.buttonHover
                                   : g_dialog.buttonFace;
            border = g_dialog.buttonBorder;
            textColor = g_dialog.textColor;
        }
        int radius = DialogScale(4);
        DrawRoundRect(dc, rect, radius, face, border, true);
        if (focused && !disabled) {
            RECT ring{rect.left + DialogScale(2),
                      rect.top + DialogScale(2),
                      rect.right - DialogScale(2),
                      rect.bottom - DialogScale(2)};
            HPEN pen = CreatePen(PS_SOLID, 1, textColor);
            HGDIOBJ oldPen = SelectObject(dc, pen);
            HGDIOBJ oldBrush =
                SelectObject(dc, GetStockObject(NULL_BRUSH));
            RoundRect(dc, ring.left, ring.top, ring.right, ring.bottom,
                      radius * 2, radius * 2);
            SelectObject(dc, oldPen);
            SelectObject(dc, oldBrush);
            DeleteObject(pen);
        }
        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, textColor);
        HGDIOBJ oldFont = SelectObject(dc, g_dialog.font);
        RECT textRect = rect;
        DrawTextW(dc, text.c_str(), -1, &textRect,
                  DT_CENTER | DT_VCENTER | DT_SINGLELINE |
                      DT_END_ELLIPSIS);
        SelectObject(dc, oldFont);
    });
}

void DrawProgressItem(DRAWITEMSTRUCT* dis) {
    DrawItemBuffered(dis, [&](HDC dc, const RECT& rect) {
        FillDialogBackground(dc, rect);
        int trackHeight = DialogScale(4);
        if (trackHeight < 3) trackHeight = 3;
        int trackTop = rect.top + ((rect.bottom - rect.top) -
                                   trackHeight) / 2;
        RECT track{rect.left, trackTop, rect.right,
                   trackTop + trackHeight};
        int radius = trackHeight / 2;
        DrawRoundRect(dc, track, radius, g_dialog.trackColor,
                      g_dialog.trackColor, false);

        int trackWidth = track.right - track.left;
        RECT fill{};
        bool hasFill = false;
        if (g_dialog.progressMarquee) {
            int segment = trackWidth * 35 / 100;
            int span = trackWidth + segment;
            int phase = span > 0 ? g_dialog.marqueePhase % span : 0;
            fill = RECT{track.left + phase - segment, track.top,
                        track.left + phase, track.bottom};
            hasFill = segment > 0;
        } else {
            int percent = g_dialog.progressPercent;
            if (percent < 0) percent = 0;
            if (percent > 100) percent = 100;
            int fillWidth = trackWidth * percent / 100;
            fill = RECT{track.left, track.top,
                        track.left + fillWidth, track.bottom};
            hasFill = fillWidth > 0;
        }
        if (hasFill) {
            HRGN clip = CreateRoundRectRgn(track.left, track.top,
                                           track.right + 1,
                                           track.bottom + 1,
                                           radius * 2, radius * 2);
            int saved = SaveDC(dc);
            SelectClipRgn(dc, clip);
            HBRUSH brush = CreateSolidBrush(g_dialog.accent);
            FillRect(dc, &fill, brush);
            DeleteObject(brush);
            RestoreDC(dc, saved);
            DeleteObject(clip);
        }
    });
}

void DrawLabelItem(DRAWITEMSTRUCT* dis) {
    std::wstring text = ControlText(dis->hwndItem);
    DrawItemBuffered(dis, [&](HDC dc, const RECT& rect) {
        FillDialogBackground(dc, rect);
        SetBkMode(dc, TRANSPARENT);
        size_t split = text.find(L'\n');
        std::wstring title = split == std::wstring::npos
                                 ? text
                                 : text.substr(0, split);
        std::wstring body = split == std::wstring::npos
                                ? L""
                                : text.substr(split + 1);
        SetTextColor(dc, g_dialog.textColor);
        HGDIOBJ oldFont = SelectObject(dc, g_dialog.titleFont);
        RECT titleRect{rect.left, rect.top, rect.right,
                       rect.top + DialogScale(24)};
        DrawTextW(dc, title.c_str(), -1, &titleRect,
                  DT_LEFT | DT_TOP | DT_SINGLELINE | DT_END_ELLIPSIS);
        if (!body.empty()) {
            SelectObject(dc, g_dialog.font);
            SetTextColor(dc, g_dialog.subTextColor);
            RECT bodyRect{rect.left, rect.top + DialogScale(28),
                          rect.right, rect.bottom};
            DrawTextW(dc, body.c_str(), -1, &bodyRect,
                      DT_LEFT | DT_TOP | DT_WORDBREAK);
        }
        SelectObject(dc, oldFont);
    });
}

void DrawStatusItem(DRAWITEMSTRUCT* dis) {
    std::wstring text = ControlText(dis->hwndItem);
    DrawItemBuffered(dis, [&](HDC dc, const RECT& rect) {
        FillDialogBackground(dc, rect);
        if (text.empty()) return;
        SetBkMode(dc, TRANSPARENT);
        SetTextColor(dc, g_dialog.subTextColor);
        HGDIOBJ oldFont = SelectObject(dc, g_dialog.font);
        RECT textRect = rect;
        DrawTextW(dc, text.c_str(), -1, &textRect,
                  DT_LEFT | DT_TOP | DT_WORDBREAK);
        SelectObject(dc, oldFont);
    });
}

LRESULT CALLBACK ButtonSubclassProc(HWND hwnd, UINT msg, WPARAM wParam,
                                    LPARAM lParam, UINT_PTR, DWORD_PTR) {
    switch (msg) {
    case WM_MOUSEMOVE:
        if (g_dialog.hoverButton != hwnd) {
            g_dialog.hoverButton = hwnd;
            TRACKMOUSEEVENT tme{};
            tme.cbSize = sizeof(tme);
            tme.dwFlags = TME_LEAVE;
            tme.hwndTrack = hwnd;
            TrackMouseEvent(&tme);
            InvalidateRect(hwnd, nullptr, FALSE);
        }
        break;
    case WM_MOUSELEAVE:
        if (g_dialog.hoverButton == hwnd) {
            g_dialog.hoverButton = nullptr;
            InvalidateRect(hwnd, nullptr, FALSE);
        }
        break;
    case WM_NCDESTROY:
        RemoveWindowSubclass(hwnd, ButtonSubclassProc, 1);
        break;
    }
    return DefSubclassProc(hwnd, msg, wParam, lParam);
}

void StopMarqueeTimer() {
    if (g_dialog.marqueeTimer && g_dialog.hwnd) {
        KillTimer(g_dialog.hwnd, 1);
        g_dialog.marqueeTimer = false;
    }
}

void SetDialogBusy(bool busy) {
    EnableWindow(g_dialog.installButton, !busy);
    InvalidateRect(g_dialog.installButton, nullptr, FALSE);
    InvalidateRect(g_dialog.cancelButton, nullptr, FALSE);
    ShowWindow(g_dialog.progress, busy ? SW_SHOW : SW_HIDE);
    if (busy) {
        g_dialog.progressPercent = 0;
        g_dialog.progressMarquee = false;
        StopMarqueeTimer();
        InvalidateRect(g_dialog.progress, nullptr, FALSE);
    } else {
        StopMarqueeTimer();
    }
}

LRESULT CALLBACK DialogProc(HWND hwnd, UINT msg, WPARAM wParam,
                            LPARAM lParam) {
    switch (msg) {
    case WM_ERASEBKGND: {
        RECT client{};
        GetClientRect(hwnd, &client);
        FillDialogBackground(reinterpret_cast<HDC>(wParam), client);
        return 1;
    }
    case WM_DRAWITEM: {
        auto* dis = reinterpret_cast<DRAWITEMSTRUCT*>(lParam);
        switch (dis->CtlID) {
        case IDC_INSTALL:
        case IDC_CANCEL:
            DrawButtonItem(dis);
            return TRUE;
        case IDC_PROGRESS:
            DrawProgressItem(dis);
            return TRUE;
        case IDC_LABEL:
            DrawLabelItem(dis);
            return TRUE;
        case IDC_STATUS:
            DrawStatusItem(dis);
            return TRUE;
        }
        break;
    }
    case WM_CTLCOLORSTATIC:
        SetBkMode(reinterpret_cast<HDC>(wParam), TRANSPARENT);
        SetTextColor(reinterpret_cast<HDC>(wParam),
                     g_dialog.textColor);
        return reinterpret_cast<LRESULT>(
            GetStockObject(HOLLOW_BRUSH));
    case DM_GETDEFID:
        // Owner-draw buttons lose BS_DEFPUSHBUTTON; keep Enter
        // activating Install through the dialog manager.
        return MAKELRESULT(IDC_INSTALL, DC_HASDEFID);
    case DM_SETDEFID:
        return TRUE;
    case WM_TIMER:
        if (wParam == 1) {
            g_dialog.marqueePhase += DialogScale(6);
            RECT client{};
            GetClientRect(g_dialog.progress, &client);
            int segment = client.right * 35 / 100;
            if (g_dialog.marqueePhase > client.right + segment)
                g_dialog.marqueePhase = 0;
            InvalidateRect(g_dialog.progress, nullptr, FALSE);
        }
        return 0;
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
            g_dialog.progressMarquee = false;
            StopMarqueeTimer();
            g_dialog.progressPercent = percent;
        } else {
            g_dialog.progressMarquee = true;
            if (!g_dialog.marqueeTimer) {
                g_dialog.marqueePhase = 0;
                SetTimer(hwnd, 1, 30, nullptr);
                g_dialog.marqueeTimer = true;
            }
        }
        InvalidateRect(g_dialog.progress, nullptr, FALSE);
        return 0;
    }
    case WM_APP_STATUS: {
        auto* text = reinterpret_cast<std::wstring*>(lParam);
        SetWindowTextW(g_dialog.status, text->c_str());
        delete text;
        InvalidateRect(g_dialog.status, nullptr, FALSE);
        return 0;
    }
    case WM_APP_FINISHED:
        if (wParam == 1) {
            g_dialog.success = true;
            DestroyWindow(hwnd);
        } else {
            SetDialogBusy(false);
            EnableWindow(g_dialog.cancelButton, TRUE);
            if (g_dialog.cancelRequested) {
                SetWindowTextW(g_dialog.status,
                               L"キャンセルしました。");
                InvalidateRect(g_dialog.status, nullptr, FALSE);
            }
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
    // No class brush: WM_ERASEBKGND paints the theme colour (or
    // black to let Mica through), avoiding a white flash.
    wc.hbrBackground = nullptr;
    wc.lpszClassName = L"TideRuntimeDialog";
    wc.hIcon = LoadIconW(instance, MAKEINTRESOURCEW(1));
    RegisterClassW(&wc);

    UINT dpi = GetDpiForSystem();
    g_dialog.dpi = static_cast<int>(dpi);
    auto scale = [dpi](int value) {
        return MulDiv(value, static_cast<int>(dpi), 96);
    };
    InitDialogTheme();
    g_dialog.font = CreateFluentFont(scale(14), FW_NORMAL);
    g_dialog.titleFont = CreateFluentFont(scale(17), 600);

    const int width = scale(480);
    const int height = scale(264);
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

    // Fluent chrome: rounded corners, dark title bar following
    // the app theme, and a Mica backdrop extended into the
    // client area. Every call is best-effort: on older Windows
    // they fail and the dialog falls back to the painted theme
    // background. Attribute ids are numeric because
    // DWMWA_SYSTEMBACKDROP_TYPE is missing from older SDKs.
    {
        constexpr DWORD kDwmwaUseImmersiveDarkMode = 20;
        constexpr DWORD kDwmwaWindowCornerPreference = 33;
        constexpr DWORD kDwmwaSystemBackdropType = 38;
        BOOL darkMode = g_dialog.darkTheme ? TRUE : FALSE;
        DwmSetWindowAttribute(hwnd, kDwmwaUseImmersiveDarkMode,
                              &darkMode, sizeof(darkMode));
        int corner = 2;  // DWMWCP_ROUND
        DwmSetWindowAttribute(hwnd, kDwmwaWindowCornerPreference,
                              &corner, sizeof(corner));
        int backdrop = 2;  // DWMSBT_MAINWINDOW (Mica)
        if (SUCCEEDED(DwmSetWindowAttribute(
                hwnd, kDwmwaSystemBackdropType, &backdrop,
                sizeof(backdrop)))) {
            MARGINS margins{-1, -1, -1, -1};
            g_dialog.micaActive = SUCCEEDED(
                DwmExtendFrameIntoClientArea(hwnd, &margins));
        }
    }

    RECT client{};
    GetClientRect(hwnd, &client);
    const int margin = scale(24);
    const int clientWidth = client.right - margin * 2;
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

    // All four controls are owner-drawn (Fluent look); ids,
    // texts and the messages driving them are unchanged.
    g_dialog.label = makeControl(
        L"STATIC",
        L".NET 11 Desktop Runtimeを導入してください。\n"
        L"Tide の実行には .NET 11 Desktop Runtime が必要です。",
        SS_OWNERDRAW, margin, margin, clientWidth, scale(52),
        IDC_LABEL);
    g_dialog.progress = makeControl(
        L"STATIC", L"", SS_OWNERDRAW, margin, margin + scale(64),
        clientWidth, scale(16), IDC_PROGRESS);
    ShowWindow(g_dialog.progress, SW_HIDE);
    g_dialog.status = makeControl(L"STATIC", L"", SS_OWNERDRAW, margin,
                                  margin + scale(88), clientWidth,
                                  scale(40), IDC_STATUS);

    const int buttonWidth = scale(112);
    const int buttonHeight = scale(32);
    const int buttonY = client.bottom - margin - buttonHeight;
    g_dialog.cancelButton = makeControl(
        L"BUTTON", L"キャンセル", BS_OWNERDRAW | WS_TABSTOP,
        client.right - margin - buttonWidth * 2 - scale(8), buttonY,
        buttonWidth, buttonHeight, IDC_CANCEL);
    g_dialog.installButton = makeControl(
        L"BUTTON", L"インストール", BS_OWNERDRAW | WS_TABSTOP,
        client.right - margin - buttonWidth, buttonY, buttonWidth,
        buttonHeight, IDC_INSTALL);
    SetWindowSubclass(g_dialog.cancelButton, ButtonSubclassProc, 1, 0);
    SetWindowSubclass(g_dialog.installButton, ButtonSubclassProc, 1, 0);
    SendMessageW(hwnd, DM_SETDEFID, IDC_INSTALL, 0);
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
    StopMarqueeTimer();
    if (g_dialog.font) DeleteObject(g_dialog.font);
    if (g_dialog.titleFont) DeleteObject(g_dialog.titleFont);
    if (g_dialog.bgBrush) DeleteObject(g_dialog.bgBrush);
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
