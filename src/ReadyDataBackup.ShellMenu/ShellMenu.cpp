// ReadyDataBackupShell.dll: "Back up with Ready Data Backup" in Windows 11's modern File Explorer menu.
//
// Windows 11 shows an app's command in its short right-click menu (or in its "App extensions" submenu) only when the
// command comes from an IExplorerCommand COM class declared by an app package. The companion's identity package
// (Package\AppxManifest.xml) declares this class; this DLL sits next to ReadyDataBackupCompanion.exe in Program Files.
//
// The handler does as little as possible inside File Explorer: it names the command and, when clicked, starts
// ReadyDataBackupCompanion.exe --add "<path>" ... with the selected items, exactly like the classic menu entry.
// Native code with the C runtime linked in statically, so nothing else has to be installed.

#include <windows.h>
#include <shlwapi.h>
#include <shobjidl_core.h>
#include <shlobj_core.h>
#include <string>
#include <vector>
#include <new>

#pragma comment(lib, "shlwapi.lib")
#pragma comment(lib, "shell32.lib")
#pragma comment(lib, "ole32.lib")
#pragma comment(lib, "user32.lib")

namespace
{
    HMODULE g_module = nullptr;
    LONG g_objects = 0;
    LONG g_locks = 0;

    // {2977ACCF-81D6-4A92-A590-9603235B5078}: must match Package\AppxManifest.xml.
    const CLSID CLSID_BackupCommand = { 0x2977accf, 0x81d6, 0x4a92, { 0xa5, 0x90, 0x96, 0x03, 0x23, 0x5b, 0x50, 0x78 } };

    const wchar_t* const Title = L"Back up with Ready Data Backup";

    // Leave room below CreateProcess's 32767-character limit.
    const size_t MaxCommandLine = 30000;

    std::wstring ModuleDirectory()
    {
        std::vector<wchar_t> buffer(MAX_PATH);
        for (;;)
        {
            DWORD n = GetModuleFileNameW(g_module, buffer.data(), static_cast<DWORD>(buffer.size()));
            if (n == 0) return L"";
            if (n < buffer.size()) break;
            buffer.resize(buffer.size() * 2);
        }
        std::wstring path(buffer.data());
        size_t slash = path.find_last_of(L'\\');
        return slash == std::wstring::npos ? L"" : path.substr(0, slash);
    }

    std::wstring CompanionExe() { return ModuleDirectory() + L"\\ReadyDataBackupCompanion.exe"; }

    // One command-line argument. Paths can't contain quotes; a trailing backslash ("D:\") is doubled so it doesn't
    // escape the closing quote.
    std::wstring Quote(const std::wstring& path)
    {
        std::wstring q = L"\"" + path;
        if (!path.empty() && path.back() == L'\\') q += L'\\';
        return q + L"\"";
    }

    std::wstring FileSystemPath(IShellItem* item)
    {
        PWSTR raw = nullptr;
        std::wstring path;
        if (SUCCEEDED(item->GetDisplayName(SIGDN_FILESYSPATH, &raw)) && raw)
        {
            path = raw;
            CoTaskMemFree(raw);
        }
        return path;
    }

    HRESULT StartCompanion(const std::vector<std::wstring>& paths, size_t first, size_t& next)
    {
        const std::wstring exe = CompanionExe();
        std::wstring command = Quote(exe) + L" --add";
        next = first;
        while (next < paths.size())
        {
            std::wstring arg = L" " + Quote(paths[next]);
            if (next > first && command.size() + arg.size() > MaxCommandLine) break;
            command += arg;
            next++;
        }
        std::vector<wchar_t> buffer(command.begin(), command.end());
        buffer.push_back(L'\0');
        STARTUPINFOW si = { sizeof(si) };
        PROCESS_INFORMATION pi = {};
        if (!CreateProcessW(exe.c_str(), buffer.data(), nullptr, nullptr, FALSE, 0, nullptr, nullptr, &si, &pi))
            return HRESULT_FROM_WIN32(GetLastError());
        // Its window (or the running copy's, which it asks to come forward) may take the foreground.
        AllowSetForegroundWindow(pi.dwProcessId);
        CloseHandle(pi.hThread);
        CloseHandle(pi.hProcess);
        return S_OK;
    }

    class BackupCommand final : public IExplorerCommand, public IObjectWithSite
    {
    public:
        BackupCommand() { InterlockedIncrement(&g_objects); }

        // IUnknown
        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
        {
            static const QITAB table[] = {
                QITABENT(BackupCommand, IExplorerCommand),
                QITABENT(BackupCommand, IObjectWithSite),
                { nullptr, 0 },
            };
            return QISearch(this, table, riid, ppv);
        }
        IFACEMETHODIMP_(ULONG) AddRef() override { return InterlockedIncrement(&_refs); }
        IFACEMETHODIMP_(ULONG) Release() override
        {
            LONG refs = InterlockedDecrement(&_refs);
            if (refs == 0) delete this;
            return refs;
        }

        // IExplorerCommand
        IFACEMETHODIMP GetTitle(IShellItemArray*, LPWSTR* name) override { return SHStrDupW(Title, name); }

        IFACEMETHODIMP GetIcon(IShellItemArray*, LPWSTR* icon) override
        {
            std::wstring location = CompanionExe() + L",0";
            return SHStrDupW(location.c_str(), icon);
        }

        IFACEMETHODIMP GetToolTip(IShellItemArray*, LPWSTR* tip) override
        {
            *tip = nullptr;
            return E_NOTIMPL;
        }

        IFACEMETHODIMP GetCanonicalName(GUID* name) override
        {
            *name = CLSID_BackupCommand;
            return S_OK;
        }

        // Shown for files and folders on this PC; hidden for things without a path (This PC, Recycle Bin, phones...).
        IFACEMETHODIMP GetState(IShellItemArray* items, BOOL, EXPCMDSTATE* state) override
        {
            *state = ECS_ENABLED;
            DWORD count = 0;
            if (items && SUCCEEDED(items->GetCount(&count)) && count > 0)
            {
                IShellItem* item = nullptr;
                if (SUCCEEDED(items->GetItemAt(0, &item)))
                {
                    SFGAOF attributes = 0;
                    if (SUCCEEDED(item->GetAttributes(SFGAO_FILESYSTEM, &attributes)) && !(attributes & SFGAO_FILESYSTEM))
                        *state = ECS_HIDDEN;
                    item->Release();
                }
            }
            return S_OK;
        }

        IFACEMETHODIMP Invoke(IShellItemArray* items, IBindCtx*) override
        {
            std::vector<std::wstring> paths;
            DWORD count = 0;
            if (items && SUCCEEDED(items->GetCount(&count)))
            {
                for (DWORD i = 0; i < count; i++)
                {
                    IShellItem* item = nullptr;
                    if (FAILED(items->GetItemAt(i, &item))) continue;
                    std::wstring path = FileSystemPath(item);
                    if (!path.empty()) paths.push_back(path);
                    item->Release();
                }
            }
            // Right-click on the empty space of a folder: the folder being shown.
            if (paths.empty())
            {
                std::wstring folder = CurrentFolder();
                if (!folder.empty()) paths.push_back(folder);
            }
            if (paths.empty()) return S_OK;

            // Very large selections are split over several starts; the companion collects them into one window.
            size_t first = 0;
            while (first < paths.size())
            {
                size_t next = first;
                HRESULT hr = StartCompanion(paths, first, next);
                if (FAILED(hr)) return hr;
                first = next;
            }
            return S_OK;
        }

        IFACEMETHODIMP GetFlags(EXPCMDFLAGS* flags) override
        {
            *flags = ECF_DEFAULT;
            return S_OK;
        }

        IFACEMETHODIMP EnumSubCommands(IEnumExplorerCommand** commands) override
        {
            *commands = nullptr;
            return E_NOTIMPL;
        }

        // IObjectWithSite (File Explorer passes its window, which knows the folder being shown)
        IFACEMETHODIMP SetSite(IUnknown* site) override
        {
            if (_site) _site->Release();
            _site = site;
            if (_site) _site->AddRef();
            return S_OK;
        }

        IFACEMETHODIMP GetSite(REFIID riid, void** ppv) override
        {
            *ppv = nullptr;
            return _site ? _site->QueryInterface(riid, ppv) : E_FAIL;
        }

    private:
        ~BackupCommand()
        {
            if (_site) _site->Release();
            InterlockedDecrement(&g_objects);
        }

        std::wstring CurrentFolder()
        {
            std::wstring path;
            if (!_site) return path;
            IServiceProvider* services = nullptr;
            if (FAILED(_site->QueryInterface(IID_PPV_ARGS(&services)))) return path;
            IShellBrowser* browser = nullptr;
            if (SUCCEEDED(services->QueryService(SID_STopLevelBrowser, IID_PPV_ARGS(&browser))))
            {
                IShellView* view = nullptr;
                if (SUCCEEDED(browser->QueryActiveShellView(&view)))
                {
                    IFolderView* folderView = nullptr;
                    if (SUCCEEDED(view->QueryInterface(IID_PPV_ARGS(&folderView))))
                    {
                        IShellItem* folder = nullptr;
                        if (SUCCEEDED(folderView->GetFolder(IID_PPV_ARGS(&folder))))
                        {
                            path = FileSystemPath(folder);
                            folder->Release();
                        }
                        folderView->Release();
                    }
                    view->Release();
                }
                browser->Release();
            }
            services->Release();
            return path;
        }

        LONG _refs = 1;
        IUnknown* _site = nullptr;
    };

    class ClassFactory final : public IClassFactory
    {
    public:
        IFACEMETHODIMP QueryInterface(REFIID riid, void** ppv) override
        {
            static const QITAB table[] = { QITABENT(ClassFactory, IClassFactory), { nullptr, 0 } };
            return QISearch(this, table, riid, ppv);
        }
        // Static instance: lifetime is managed through LockServer.
        IFACEMETHODIMP_(ULONG) AddRef() override { return 2; }
        IFACEMETHODIMP_(ULONG) Release() override { return 1; }

        IFACEMETHODIMP CreateInstance(IUnknown* outer, REFIID riid, void** ppv) override
        {
            *ppv = nullptr;
            if (outer) return CLASS_E_NOAGGREGATION;
            BackupCommand* command = new (std::nothrow) BackupCommand();
            if (!command) return E_OUTOFMEMORY;
            HRESULT hr = command->QueryInterface(riid, ppv);
            command->Release();
            return hr;
        }

        IFACEMETHODIMP LockServer(BOOL lock) override
        {
            if (lock) InterlockedIncrement(&g_locks);
            else InterlockedDecrement(&g_locks);
            return S_OK;
        }
    };

    ClassFactory g_factory;
}

BOOL APIENTRY DllMain(HMODULE module, DWORD reason, LPVOID)
{
    if (reason == DLL_PROCESS_ATTACH)
    {
        g_module = module;
        DisableThreadLibraryCalls(module);
    }
    return TRUE;
}

STDAPI DllGetClassObject(REFCLSID clsid, REFIID riid, void** ppv)
{
    *ppv = nullptr;
    if (!IsEqualCLSID(clsid, CLSID_BackupCommand)) return CLASS_E_CLASSNOTAVAILABLE;
    return g_factory.QueryInterface(riid, ppv);
}

STDAPI DllCanUnloadNow()
{
    return g_objects == 0 && g_locks == 0 ? S_OK : S_FALSE;
}
