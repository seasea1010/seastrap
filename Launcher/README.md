# Tide native launcher

The shipped `Tide.exe` is this small native (C++, no .NET)
launcher with the managed Tide executable appended as an overlay:

```
[launcher PE][managed Tide.exe payload][56-byte footer][Authenticode cert]
```

Footer (little-endian, immediately before the certificate table
when signed, otherwise at EOF):

| field    | type       | meaning                          |
|----------|------------|----------------------------------|
| magic    | char[8]    | `TIDEOVL1`                       |
| offset   | uint64     | file offset of the payload       |
| length   | uint64     | payload length in bytes          |
| sha256   | uint8[32]  | SHA-256 of the payload           |

## Behaviour

1. Checks for the .NET 11 Desktop Runtime
   (`%ProgramFiles%\dotnet\shared\Microsoft.WindowsDesktop.App\11.*`
   and the `HKLM\SOFTWARE\dotnet\Setup\InstalledVersions\x64\sharedfx\Microsoft.WindowsDesktop.App`
   registry values).
2. If missing, shows a small dialog
   (「.NET 11 Desktop Runtimeを導入してください。」) with
   キャンセル / インストール buttons. Install downloads
   `https://aka.ms/dotnet/11.0/windowsdesktop-runtime-win-x64.exe`
   (fixed URL, HTTPS only, no HTTPS→HTTP redirect) showing
   download progress (bar + % / MB) in the same dialog; Cancel
   aborts the download. The downloaded installer is run only
   after WinVerifyTrust succeeds **and** the signer subject
   names Microsoft. After the installer exits, the runtime is
   re-checked; failure shows the reason in the dialog and Tide
   is not started.
3. Extracts the payload to
   `%TEMP%\Tide\Launcher\<first 16 hex chars of payload SHA-256>\Tide.exe`
   (hash-verified cache reuse; extraction via temp file + rename),
   sets `TIDE_LAUNCHER_PATH` to the launcher's own path, forwards
   all arguments, starts the managed copy, and exits.

The managed copy is unsigned on its own; its integrity is covered
by the launcher's Authenticode signature (which covers the whole
file including the overlay) plus the footer SHA-256 check before
extraction. Managed install/update/signer logic therefore treats
the launcher (`Paths.DistributablePath`) as the distributable.

## Building (workflow)

From the repository root, after `dotnet publish` produces the
managed `Tide.exe`:

```powershell
# 1. Regenerate version.rc from <Version> in Seastrap/Seastrap.csproj
#    (placeholder in this folder shows the exact format:
#     icon id 1 -> Seastrap/App.ico, ProductName "Tide",
#     FileVersion "<Version>.0", ProductVersion "<Version>",
#     FILEVERSION/PRODUCTVERSION comma form "<major>,<minor>,<patch>,0")
# 2. Compile resources + launcher (x64 Native Tools environment):
rc /nologo /fo Launcher\version.res Launcher\version.rc
cl /nologo /O2 /MT /EHsc /DUNICODE /D_UNICODE /Fo:Launcher\ `
   Launcher\TideLauncher.cpp Launcher\version.res `
   /Fe:Launcher\TideLauncher.exe `
   /link /SUBSYSTEM:WINDOWS winhttp.lib wintrust.lib crypt32.lib `
         bcrypt.lib comctl32.lib shell32.lib advapi32.lib
# 3. Append the managed payload:
.\Launcher\Append-Overlay.ps1 -Launcher .\Launcher\TideLauncher.exe `
    -Payload .\Seastrap\bin\Release\net11.0-windows\win-x64\publish\Tide.exe `
    -Output .\Tide.exe
# 4. Sign .\Tide.exe (after appending; the signature must cover
#    launcher + payload + footer).
```

Only the resulting launcher `Tide.exe` is the artifact; the raw
managed publish output must not be shipped on its own.
