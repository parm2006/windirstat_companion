// WinDirStat - Windows Directory Statistics
// Copyright © WinDirStat Team
//
// SPDX-License-Identifier: GPL-3.0-or-later
// Distributed WITHOUT ANY WARRANTY; see LICENSE.md for details.

#include "pch.h"
#include "AiAgentPane.h"
#include <contrib/webview2/WebView2.h>
#include <winhttp.h>
#include <deque>
#include <mutex>

#pragma comment(lib, "winhttp.lib")

namespace
{
    using CreateWebView2EnvFn = HRESULT(STDAPICALLTYPE*)(
        PCWSTR browserExecutableFolder,
        PCWSTR userDataFolder,
        ICoreWebView2EnvironmentOptions* environmentOptions,
        ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler* environmentCreatedHandler);

    template <typename Interface, const IID& InterfaceId, typename Arg1, typename Arg2, typename Callback>
    class ComCallback final : public Interface
    {
    public:
        explicit ComCallback(Callback cb) : m_refCount(1), m_callback(std::move(cb)) {}

        HRESULT STDMETHODCALLTYPE QueryInterface(REFIID riid, void** ppvObject) override
        {
            if (ppvObject == nullptr) return E_POINTER;
            *ppvObject = nullptr;
            if (IsEqualIID(riid, IID_IUnknown) || IsEqualIID(riid, InterfaceId))
            {
                *ppvObject = static_cast<Interface*>(this);
                AddRef();
                return S_OK;
            }
            return E_NOINTERFACE;
        }

        ULONG STDMETHODCALLTYPE AddRef() override
        {
            return static_cast<ULONG>(InterlockedIncrement(&m_refCount));
        }

        ULONG STDMETHODCALLTYPE Release() override
        {
            const ULONG count = static_cast<ULONG>(InterlockedDecrement(&m_refCount));
            if (count == 0) delete this;
            return count;
        }

        HRESULT STDMETHODCALLTYPE Invoke(Arg1 a1, Arg2 a2) override
        {
            return m_callback(a1, a2);
        }

    private:
        LONG m_refCount;
        Callback m_callback;
    };

    template <typename Interface, const IID& InterfaceId, typename Arg1, typename Arg2, typename Callback>
    Interface* MakeComCallback(Callback&& cb)
    {
        return new ComCallback<Interface, InterfaceId, Arg1, Arg2, std::decay_t<Callback>>(
            std::forward<Callback>(cb));
    }

    std::string WideToUtf8(const std::wstring_view wide)
    {
        if (wide.empty()) return {};
        const int needed = WideCharToMultiByte(
            CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()),
            nullptr, 0, nullptr, nullptr);
        if (needed <= 0) return {};
        std::string utf8(static_cast<std::size_t>(needed), '\0');
        WideCharToMultiByte(
            CP_UTF8, 0, wide.data(), static_cast<int>(wide.size()),
            utf8.data(), needed, nullptr, nullptr);
        return utf8;
    }

    std::wstring GenerateHexToken()
    {
        std::array<std::uint8_t, 32> bytes{};
        if (BCryptGenRandom(nullptr, bytes.data(), static_cast<ULONG>(bytes.size()),
                BCRYPT_USE_SYSTEM_PREFERRED_RNG) != 0)
        {
            return {};
        }

        static constexpr wchar_t kHex[] = L"0123456789abcdef";
        std::wstring token;
        token.reserve(bytes.size() * 2);
        for (const std::uint8_t b : bytes)
        {
            token.push_back(kHex[(b >> 4) & 0xF]);
            token.push_back(kHex[b & 0xF]);
        }
        return token;
    }

    std::wstring ResolveCompanionExePath()
    {
        const std::filesystem::path appDir = std::filesystem::path(GetAppFileName()).parent_path();
        const std::filesystem::path candidate = appDir / L"companion" / L"DiskAssistant.exe";
        if (std::filesystem::exists(candidate)) return candidate.wstring();
        return {};
    }

    std::wstring ResolveWebView2LoaderPath()
    {
        const std::filesystem::path appDir = std::filesystem::path(GetAppFileName()).parent_path();
        const std::filesystem::path companionLoader = appDir / L"companion" / L"WebView2Loader.dll";
        if (std::filesystem::exists(companionLoader)) return companionLoader.wstring();
        const std::filesystem::path siblingLoader = appDir / L"WebView2Loader.dll";
        if (std::filesystem::exists(siblingLoader)) return siblingLoader.wstring();
        return {};
    }

    std::wstring ResolveWebView2UserDataFolder()
    {
        PWSTR localAppData = nullptr;
        std::filesystem::path base;
        if (SUCCEEDED(SHGetKnownFolderPath(FOLDERID_LocalAppData, 0, nullptr, &localAppData)) &&
            localAppData != nullptr)
        {
            base = localAppData;
            CoTaskMemFree(localAppData);
        }
        else
        {
            wchar_t tempPath[MAX_PATH]{};
            GetTempPathW(MAX_PATH, tempPath);
            base = tempPath;
        }

        const std::filesystem::path folder = base / L"WinDirStatCompanion" / L"WebView2";
        std::error_code ec;
        std::filesystem::create_directories(folder, ec);
        return folder.wstring();
    }

    std::wstring CreateTempPortFilePath()
    {
        wchar_t tempDir[MAX_PATH]{};
        GetTempPathW(MAX_PATH, tempDir);
        const DWORD pid = GetCurrentProcessId();
        const std::uint64_t tick = GetTickCount64();
        return (std::filesystem::path(tempDir) /
            std::format(L"WDA_srv_{}_{}.port", pid, tick)).wstring();
    }

    void SendLoopbackPost(
        HINTERNET hSession,
        std::uint16_t port,
        const std::wstring& token,
        const std::wstring& path,
        const std::string& utf8Body)
    {
        if (hSession == nullptr || port == 0) return;

        HINTERNET hConnect = WinHttpConnect(hSession, L"127.0.0.1", port, 0);
        if (hConnect == nullptr) return;

        HINTERNET hRequest = WinHttpOpenRequest(
            hConnect, L"POST", path.c_str(),
            nullptr, WINHTTP_NO_REFERER, WINHTTP_DEFAULT_ACCEPT_TYPES, 0);
        if (hRequest != nullptr)
        {
            const std::wstring headers = std::format(
                L"Content-Type: application/json; charset=utf-8\r\nX-Wds-Token: {}\r\n",
                token);
            WinHttpAddRequestHeaders(
                hRequest, headers.c_str(), static_cast<DWORD>(-1L),
                WINHTTP_ADDREQ_FLAG_ADD | WINHTTP_ADDREQ_FLAG_REPLACE);

            if (WinHttpSendRequest(
                    hRequest,
                    WINHTTP_NO_ADDITIONAL_HEADERS, 0,
                    const_cast<char*>(utf8Body.data()),
                    static_cast<DWORD>(utf8Body.size()),
                    static_cast<DWORD>(utf8Body.size()),
                    0))
            {
                WinHttpReceiveResponse(hRequest, nullptr);
            }
            WinHttpCloseHandle(hRequest);
        }

        WinHttpCloseHandle(hConnect);
    }
}

// -----------------------------------------------------------------------------
// CAiSplitterBar
// -----------------------------------------------------------------------------

std::span<const RouteEntry> CAiSplitterBar::Routes()
{
    static constexpr std::array entries
    {
        Route::Window<&OnEraseBkgnd>(WM_ERASEBKGND),
        Route::Window<&OnPaint>(WM_PAINT),
        Route::Window<&OnLButtonDown>(WM_LBUTTONDOWN),
        Route::Window<&OnLButtonUp>(WM_LBUTTONUP),
        Route::Window<&OnMouseMove>(WM_MOUSEMOVE),
        Route::Window<&OnCaptureChanged>(WM_CAPTURECHANGED),
        Route::Window<&OnCancelMode>(WM_CANCELMODE),
        Route::Window<&OnSetCursor>(WM_SETCURSOR),
    };
    return entries;
}

bool CAiSplitterBar::CreateBar(CWnd* parent)
{
    const LPCWSTR cls = RegisterWindowClass(0, LoadCursorW(nullptr, IDC_SIZEWE));
    const CRect rc(0, 0, 5, 100);
    return CreateEx(0, cls, nullptr, WS_CHILD | WS_VISIBLE | WS_CLIPSIBLINGS, rc, parent, ControlId);
}

void CAiSplitterBar::OnPaint()
{
    CPaintDC dc(this);
    const CRect rc = GetClientRect();
    const bool dark = DarkMode::IsDarkModeActive();
    const COLORREF bg = dark ? RGB(32, 32, 32) : DarkMode::Color(DarkMode::ColorRole::Control);
    const COLORREF accent = dark ? RGB(64, 64, 64) : DarkMode::Color(DarkMode::ColorRole::Shadow);

    dc.FillSolidRect(rc, bg);
    const int midX = rc.left + rc.Width() / 2;
    dc.FillSolidRect(CRect(midX, rc.top, midX + 1, rc.bottom), accent);
}

bool CAiSplitterBar::OnSetCursor(WindowRef, const UINT nHitTest, UINT)
{
    if (nHitTest == HTCLIENT)
    {
        SetCursor(LoadCursorW(nullptr, IDC_SIZEWE));
        return true;
    }
    return static_cast<bool>(CallDefaultHandler());
}

void CAiSplitterBar::OnLButtonDown(UINT, CPoint)
{
    POINT ptScreen{};
    GetCursorPos(&ptScreen);
    m_tracking = true;
    m_dragStartScreenX = ptScreen.x;
    m_dragStartWidth = static_cast<int>(COptions::AiPanelWidth);
    SetCapture();
}

void CAiSplitterBar::OnMouseMove(UINT, CPoint)
{
    if (!m_tracking) return;
    POINT ptScreen{};
    if (!GetCursorPos(&ptScreen)) return;

    const int deltaScreen = m_dragStartScreenX - ptScreen.x;
    const int deltaDips = UnscaleForDpi(deltaScreen, m_hWnd);
    COptions::AiPanelWidth = std::clamp(m_dragStartWidth + deltaDips, 260, 1000);
    if (CMainFrame* frame = CMainFrame::Get())
    {
        frame->UpdateLayout();
    }
}

void CAiSplitterBar::StopTracking(const bool accept)
{
    if (!m_tracking) return;
    m_tracking = false;
    if (HasCapture()) ReleaseCapture();
    if (!accept)
    {
        COptions::AiPanelWidth = m_dragStartWidth;
        if (CMainFrame* frame = CMainFrame::Get()) frame->UpdateLayout();
    }
}

void CAiSplitterBar::OnLButtonUp(UINT, CPoint)
{
    StopTracking(true);
}

void CAiSplitterBar::OnCaptureChanged(WindowRef pWnd)
{
    if (m_tracking && (pWnd == nullptr || pWnd.Handle() != m_hWnd))
    {
        m_tracking = false;
        if (CMainFrame* frame = CMainFrame::Get()) frame->UpdateLayout();
    }
}

void CAiSplitterBar::OnCancelMode()
{
    StopTracking(false);
}

// -----------------------------------------------------------------------------
// CAiAgentPane
// -----------------------------------------------------------------------------

struct CAiAgentPane::Impl
{
    std::wstring token;
    std::wstring portFilePath;
    std::wstring statusText = L"Starting WinDirStat AI Agent...";

    HANDLE jobObject = nullptr;
    HANDLE serverProcess = nullptr;
    HMODULE wv2Loader = nullptr;

    CComPtr<ICoreWebView2Environment> environment;
    CComPtr<ICoreWebView2Controller> controller;
    CComPtr<ICoreWebView2> webView;

    std::atomic<bool> shuttingDown{ false };
    std::atomic<bool> serverReady{ false };
    std::atomic<bool> webViewReady{ false };
    std::atomic<std::uint16_t> serverPort{ 0 };

    std::mutex queueMutex;
    std::condition_variable queueCv;
    std::optional<std::string> pendingScanJson;
    std::optional<std::string> pendingSelectionJson;
    std::deque<std::pair<std::string, std::string>> immediateQueue;

    std::jthread waitThread;
    std::jthread httpThread;
};

std::span<const RouteEntry> CAiAgentPane::Routes()
{
    static constexpr std::array entries
    {
        Route::Window<&OnEraseBkgnd>(WM_ERASEBKGND),
        Route::Window<&OnPaint>(WM_PAINT),
        Route::Window<&OnSize>(WM_SIZE),
        Route::Window<&OnShowWindow>(WM_SHOWWINDOW),
        Route::Window<&OnSetFocus>(WM_SETFOCUS),
        Route::Window<&OnDestroy>(WM_DESTROY),
        Route::Window<&OnServerReady>(WM_APP_AI_SERVER_READY),
        Route::Window<&OnServerFailed>(WM_APP_AI_SERVER_FAILED),
        Route::Window<&OnHostCommand>(WM_APP_AI_HOST_CMD),
    };
    return entries;
}

CAiAgentPane::CAiAgentPane()
    : m_impl(std::make_unique<Impl>())
{
}

CAiAgentPane::~CAiAgentPane()
{
    Shutdown();
}

bool CAiAgentPane::CreatePane(CWnd* parent)
{
    const LPCWSTR cls = RegisterWindowClass(0, LoadCursorW(nullptr, IDC_ARROW));
    const CRect rc(0, 0, 420, 600);
    if (!CreateEx(0, cls, nullptr, WS_CHILD | WS_VISIBLE | WS_CLIPCHILDREN | WS_CLIPSIBLINGS,
            rc, parent, ControlId))
    {
        return false;
    }

    const std::wstring exePath = ResolveCompanionExePath();
    if (exePath.empty())
    {
        m_impl->statusText = L"AI Companion executable not found in companion\\DiskAssistant.exe.";
        Invalidate();
        return true;
    }

    m_impl->token = GenerateHexToken();
    if (m_impl->token.empty())
    {
        m_impl->statusText = L"Failed to generate secure session token for AI Agent server.";
        Invalidate();
        return true;
    }
    m_impl->portFilePath = CreateTempPortFilePath();
    DeleteFileW(m_impl->portFilePath.c_str());

    m_impl->jobObject = CreateJobObjectW(nullptr, nullptr);
    if (m_impl->jobObject != nullptr)
    {
        JOBOBJECT_EXTENDED_LIMIT_INFORMATION jeli{};
        jeli.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;
        SetInformationJobObject(
            m_impl->jobObject,
            JobObjectExtendedLimitInformation,
            &jeli,
            sizeof(jeli));
    }

    std::wstring cmdLine = std::format(
        L"\"{}\" --server --token {} --parent-pid {} --port-file \"{}\"",
        exePath,
        m_impl->token,
        GetCurrentProcessId(),
        m_impl->portFilePath);

    STARTUPINFOW si{};
    si.cb = sizeof(si);
    PROCESS_INFORMATION pi{};
    const std::wstring workDir = std::filesystem::path(exePath).parent_path().wstring();

    const BOOL created = CreateProcessW(
        exePath.c_str(),
        cmdLine.data(),
        nullptr,
        nullptr,
        FALSE,
        CREATE_NO_WINDOW | CREATE_UNICODE_ENVIRONMENT,
        nullptr,
        workDir.c_str(),
        &si,
        &pi);

    if (!created)
    {
        m_impl->statusText = std::format(L"Failed to start AI Agent server (error {}).", GetLastError());
        Invalidate();
        return true;
    }

    if (m_impl->jobObject != nullptr)
    {
        AssignProcessToJobObject(m_impl->jobObject, pi.hProcess);
    }
    CloseHandle(pi.hThread);
    m_impl->serverProcess = pi.hProcess;

    const HWND paneHwnd = m_hWnd;
    m_impl->httpThread = std::jthread([this](std::stop_token st)
    {
        HINTERNET hSession = WinHttpOpen(
            L"WinDirStat-AI/1.0",
            WINHTTP_ACCESS_TYPE_NO_PROXY,
            WINHTTP_NO_PROXY_NAME,
            WINHTTP_NO_PROXY_BYPASS,
            0);
        if (hSession != nullptr)
        {
            WinHttpSetTimeouts(hSession, 1500, 1500, 3000, 3000);
        }

        while (!st.stop_requested() && !m_impl->shuttingDown.load())
        {
            std::string endpoint;
            std::string body;

            {
                std::unique_lock lock(m_impl->queueMutex);
                m_impl->queueCv.wait(lock, [&]
                {
                    return st.stop_requested() || m_impl->shuttingDown.load() ||
                        (m_impl->serverReady.load() &&
                         (!m_impl->immediateQueue.empty() ||
                          m_impl->pendingScanJson.has_value() ||
                          m_impl->pendingSelectionJson.has_value()));
                });

                if (st.stop_requested() || m_impl->shuttingDown.load()) break;

                if (!m_impl->immediateQueue.empty())
                {
                    endpoint = std::move(m_impl->immediateQueue.front().first);
                    body = std::move(m_impl->immediateQueue.front().second);
                    m_impl->immediateQueue.pop_front();
                }
                else if (m_impl->pendingScanJson.has_value())
                {
                    endpoint = "/api/context/scan";
                    body = std::move(*m_impl->pendingScanJson);
                    m_impl->pendingScanJson.reset();
                }
                else if (m_impl->pendingSelectionJson.has_value())
                {
                    endpoint = "/api/context/selection";
                    body = std::move(*m_impl->pendingSelectionJson);
                    m_impl->pendingSelectionJson.reset();
                }
            }

            if (!endpoint.empty() && hSession != nullptr)
            {
                const std::wstring widePath(endpoint.begin(), endpoint.end());
                SendLoopbackPost(
                    hSession,
                    m_impl->serverPort.load(),
                    m_impl->token,
                    widePath,
                    body);
            }
        }

        if (hSession != nullptr) WinHttpCloseHandle(hSession);
    });

    m_impl->waitThread = std::jthread([this, paneHwnd](std::stop_token st)
    {
        std::uint16_t detectedPort = 0;
        for (int attempt = 0; attempt < 350; ++attempt)
        {
            if (st.stop_requested() || m_impl->shuttingDown.load()) return;

            if (m_impl->serverProcess != nullptr &&
                WaitForSingleObject(m_impl->serverProcess, 0) == WAIT_OBJECT_0)
            {
                break;
            }

            if (std::filesystem::exists(m_impl->portFilePath))
            {
                std::ifstream in(m_impl->portFilePath, std::ios::binary);
                int parsed = 0;
                if (in && (in >> parsed) && parsed > 0 && parsed <= 65535)
                {
                    detectedPort = static_cast<std::uint16_t>(parsed);
                    in.close();
                    DeleteFileW(m_impl->portFilePath.c_str());
                    break;
                }
            }

            Sleep(40);
        }

        if (st.stop_requested() || m_impl->shuttingDown.load()) return;

        if (detectedPort > 0)
        {
            m_impl->serverPort.store(detectedPort);
            m_impl->serverReady.store(true);
            m_impl->queueCv.notify_all();
            if (IsWindow(paneHwnd))
            {
                ::PostMessageW(paneHwnd, WM_APP_AI_SERVER_READY, static_cast<WPARAM>(detectedPort), 0);
            }
        }
        else if (IsWindow(paneHwnd))
        {
            ::PostMessageW(paneHwnd, WM_APP_AI_SERVER_FAILED, 0, 0);
        }
    });

    return true;
}

void CAiAgentPane::Shutdown()
{
    if (m_impl == nullptr) return;
    const bool alreadyStopping = m_impl->shuttingDown.exchange(true);
    if (alreadyStopping) return;

    m_impl->queueCv.notify_all();
    m_impl->waitThread.request_stop();
    m_impl->httpThread.request_stop();

    if (m_impl->waitThread.joinable()) m_impl->waitThread.join();
    if (m_impl->httpThread.joinable()) m_impl->httpThread.join();

    if (m_impl->controller != nullptr)
    {
        m_impl->controller->Close();
        m_impl->controller.Release();
    }
    m_impl->webView.Release();
    m_impl->environment.Release();

    if (!m_impl->portFilePath.empty())
    {
        DeleteFileW(m_impl->portFilePath.c_str());
    }

    if (m_impl->serverProcess != nullptr)
    {
        TerminateProcess(m_impl->serverProcess, 0);
        CloseHandle(m_impl->serverProcess);
        m_impl->serverProcess = nullptr;
    }

    if (m_impl->jobObject != nullptr)
    {
        CloseHandle(m_impl->jobObject);
        m_impl->jobObject = nullptr;
    }
}

void CAiAgentPane::OnDestroy()
{
    Shutdown();
    CWnd::OnDestroy();
}

bool CAiAgentPane::ContainsWindow(const HWND hWnd) const noexcept
{
    return m_hWnd != nullptr && hWnd != nullptr && (hWnd == m_hWnd || ::IsChild(m_hWnd, hWnd));
}

bool CAiAgentPane::IsBackendReady() const noexcept
{
    return m_impl != nullptr && m_impl->serverReady.load();
}

void CAiAgentPane::FocusAgent()
{
    if (m_impl != nullptr && m_impl->controller != nullptr)
    {
        m_impl->controller->MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
    }
    else if (m_hWnd != nullptr)
    {
        SetFocus();
    }
}

void CAiAgentPane::NotifyParentMoved()
{
    if (m_impl != nullptr && m_impl->controller != nullptr)
    {
        m_impl->controller->NotifyParentWindowPositionChanged();
    }
}

void CAiAgentPane::OnSetFocus(WindowRef)
{
    if (m_impl != nullptr && m_impl->controller != nullptr)
    {
        m_impl->controller->MoveFocus(COREWEBVIEW2_MOVE_FOCUS_REASON_PROGRAMMATIC);
    }
}

void CAiAgentPane::OnSize(UINT, int, int)
{
    SyncWebViewBounds();
}

void CAiAgentPane::OnShowWindow(const bool bShow, UINT)
{
    if (m_impl != nullptr && m_impl->controller != nullptr)
    {
        m_impl->controller->put_IsVisible(bShow ? TRUE : FALSE);
        if (bShow) SyncWebViewBounds();
    }
}

void CAiAgentPane::SyncWebViewBounds()
{
    if (m_impl == nullptr || m_impl->controller == nullptr || !IsWindow(m_hWnd)) return;
    RECT rc = GetClientRect();
    m_impl->controller->put_Bounds(rc);
}

void CAiAgentPane::OnPaint()
{
    CPaintDC dc(this);
    const CRect rc = GetClientRect();
    const bool dark = DarkMode::IsDarkModeActive();
    dc.FillSolidRect(rc, dark ? RGB(32, 32, 32) : RGB(245, 247, 250));

    if (m_impl != nullptr && !m_impl->webViewReady.load())
    {
        dc.SetBkMode(TRANSPARENT);
        dc.SetTextColor(dark ? RGB(170, 170, 170) : RGB(60, 70, 85));
        const GdiObjectSelection font(&dc, GetAppFont(m_hWnd));
        CRect textRect = rc;
        textRect.Deflate(ScaleForDpi(16), ScaleForDpi(24));
        dc.DrawText(m_impl->statusText, textRect, DT_WORDBREAK | DT_CENTER | DT_VCENTER);
    }
}

LRESULT CAiAgentPane::OnServerReady(const WPARAM wParam, LPARAM)
{
    const auto port = static_cast<std::uint16_t>(wParam);
    InitializeWebView(port);
    return 0;
}

LRESULT CAiAgentPane::OnServerFailed(WPARAM, LPARAM)
{
    if (m_impl != nullptr)
    {
        m_impl->statusText = L"AI Agent backend failed to start.\nTry repairing or reinstalling WinDirStat AI.";
        Invalidate();
    }
    return 0;
}

LRESULT CAiAgentPane::OnHostCommand(const WPARAM wParam, LPARAM)
{
    if (wParam == 1)
    {
        if (CMainFrame* frame = CMainFrame::Get())
        {
            frame->SetAiPanelVisible(false);
        }
    }
    else if (wParam == 2)
    {
        CMainFrame* frame = CMainFrame::Get();
        CWinDirStatModel* model = CWinDirStatModel::Get();
        if (frame != nullptr && model != nullptr && model->IsScanSettled())
        {
            frame->PostMessage(WM_COMMAND, ID_REFRESH_ALL);
        }
    }
    return 0;
}

void CAiAgentPane::InitializeWebView(const std::uint16_t port)
{
    if (m_impl->shuttingDown.load() || !IsWindow(m_hWnd)) return;

    const std::wstring loaderPath = ResolveWebView2LoaderPath();
    if (loaderPath.empty())
    {
        m_impl->statusText = L"Missing WebView2Loader.dll next to DiskAssistant.exe.";
        Invalidate();
        return;
    }

    if (m_impl->wv2Loader == nullptr)
    {
        m_impl->wv2Loader = LoadLibraryW(loaderPath.c_str());
    }
    if (m_impl->wv2Loader == nullptr)
    {
        m_impl->statusText = std::format(L"Could not load WebView2Loader.dll (error {}).", GetLastError());
        Invalidate();
        return;
    }

    const auto createEnv = reinterpret_cast<CreateWebView2EnvFn>(
        GetProcAddress(m_impl->wv2Loader, "CreateCoreWebView2EnvironmentWithOptions"));
    if (createEnv == nullptr)
    {
        m_impl->statusText = L"Invalid WebView2Loader.dll export.";
        Invalidate();
        return;
    }

    const std::wstring userDataFolder = ResolveWebView2UserDataFolder();
    const HWND paneHwnd = m_hWnd;

    auto* envHandler = MakeComCallback<
        ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler,
        IID_ICoreWebView2CreateCoreWebView2EnvironmentCompletedHandler,
        HRESULT,
        ICoreWebView2Environment*>(
        [this, paneHwnd, port](const HRESULT envHr, ICoreWebView2Environment* env) -> HRESULT
        {
            if (m_impl == nullptr || m_impl->shuttingDown.load() || !IsWindow(paneHwnd)) return S_OK;
            if (FAILED(envHr) || env == nullptr)
            {
                m_impl->statusText = std::format(
                    L"Microsoft Edge WebView2 Runtime is required to display the embedded AI panel (HRESULT 0x{:08x}).",
                    static_cast<unsigned int>(envHr));
                Invalidate();
                return S_OK;
            }

            m_impl->environment = env;

            auto* ctrlHandler = MakeComCallback<
                ICoreWebView2CreateCoreWebView2ControllerCompletedHandler,
                IID_ICoreWebView2CreateCoreWebView2ControllerCompletedHandler,
                HRESULT,
                ICoreWebView2Controller*>(
                [this, paneHwnd, port](const HRESULT ctrlHr, ICoreWebView2Controller* controller) -> HRESULT
                {
                    if (m_impl == nullptr || m_impl->shuttingDown.load() || !IsWindow(paneHwnd)) return S_OK;
                    if (FAILED(ctrlHr) || controller == nullptr)
                    {
                        m_impl->statusText = std::format(
                            L"Could not create WebView2 controller (HRESULT 0x{:08x}).",
                            static_cast<unsigned int>(ctrlHr));
                        Invalidate();
                        return S_OK;
                    }

                    m_impl->controller = controller;
                    controller->get_CoreWebView2(&m_impl->webView);

                    CComPtr<ICoreWebView2Controller2> controller2;
                    if (SUCCEEDED(controller->QueryInterface(
                            IID_ICoreWebView2Controller2, reinterpret_cast<void**>(&controller2))) &&
                        controller2 != nullptr)
                    {
                        const COREWEBVIEW2_COLOR darkBg{ 255, 32, 32, 32 };
                        controller2->put_DefaultBackgroundColor(darkBg);
                    }

                    if (m_impl->webView != nullptr)
                    {
                        CComPtr<ICoreWebView2Settings> wvSettings;
                        if (SUCCEEDED(m_impl->webView->get_Settings(&wvSettings)) && wvSettings != nullptr)
                        {
                            wvSettings->put_IsStatusBarEnabled(FALSE);
                            wvSettings->put_AreDefaultScriptDialogsEnabled(TRUE);
                        }

                        EventRegistrationToken msgToken{};
                        auto* msgHandler = MakeComCallback<
                            ICoreWebView2WebMessageReceivedEventHandler,
                            IID_ICoreWebView2WebMessageReceivedEventHandler,
                            ICoreWebView2*,
                            ICoreWebView2WebMessageReceivedEventArgs*>(
                            [paneHwnd](ICoreWebView2*, ICoreWebView2WebMessageReceivedEventArgs* args) -> HRESULT
                            {
                                if (args == nullptr || !IsWindow(paneHwnd)) return S_OK;
                                LPWSTR jsonRaw = nullptr;
                                if (SUCCEEDED(args->get_WebMessageAsJson(&jsonRaw)) && jsonRaw != nullptr)
                                {
                                    const std::wstring msg(jsonRaw);
                                    CoTaskMemFree(jsonRaw);
                                    if (msg.find(L"\"collapse\"") != std::wstring::npos)
                                    {
                                        ::PostMessageW(paneHwnd, WM_APP_AI_HOST_CMD, 1, 0);
                                    }
                                    else if (msg.find(L"\"refresh_all\"") != std::wstring::npos ||
                                             msg.find(L"\"refresh_after_cleanup\"") != std::wstring::npos)
                                    {
                                        ::PostMessageW(paneHwnd, WM_APP_AI_HOST_CMD, 2, 0);
                                    }
                                }
                                return S_OK;
                            });
                        m_impl->webView->add_WebMessageReceived(msgHandler, &msgToken);
                        msgHandler->Release();

                        const std::wstring url = std::format(
                            L"http://127.0.0.1:{}/?token={}",
                            port,
                            m_impl->token);
                        m_impl->webView->Navigate(url.c_str());
                    }

                    SyncWebViewBounds();
                    controller->put_IsVisible(IsWindowVisible() ? TRUE : FALSE);
                    m_impl->webViewReady.store(true);
                    Invalidate();
                    return S_OK;
                });

            env->CreateCoreWebView2Controller(paneHwnd, ctrlHandler);
            ctrlHandler->Release();
            return S_OK;
        });

    const HRESULT hr = createEnv(nullptr, userDataFolder.c_str(), nullptr, envHandler);
    envHandler->Release();
    if (FAILED(hr))
    {
        m_impl->statusText = std::format(
            L"WebView2 initialization failed (HRESULT 0x{:08x}).",
            static_cast<unsigned int>(hr));
        Invalidate();
    }
}

void CAiAgentPane::EnqueueContextPost(
    const char* endpoint,
    std::wstring&& wideJson,
    const bool coalesceScan,
    const bool coalesceSelect)
{
    if (m_impl == nullptr || m_impl->shuttingDown.load() || wideJson.empty()) return;
    std::string utf8 = WideToUtf8(wideJson);
    if (utf8.empty()) return;

    {
        std::lock_guard lock(m_impl->queueMutex);
        if (coalesceScan)
        {
            m_impl->pendingScanJson = std::move(utf8);
        }
        else if (coalesceSelect)
        {
            m_impl->pendingSelectionJson = std::move(utf8);
        }
        else
        {
            m_impl->immediateQueue.emplace_back(endpoint, std::move(utf8));
        }
    }
    m_impl->queueCv.notify_all();
}

void CAiAgentPane::PostScanContextJson(std::wstring wideJson)
{
    EnqueueContextPost("/api/context/scan", std::move(wideJson), true, false);
}

void CAiAgentPane::PostSelectionContextJson(std::wstring wideJson)
{
    EnqueueContextPost("/api/context/selection", std::move(wideJson), false, true);
}

void CAiAgentPane::PostExplainContextJson(std::wstring wideJson)
{
    EnqueueContextPost("/api/context/explain", std::move(wideJson), false, false);
}

void CAiAgentPane::PostAuditContextJson(std::wstring wideJson)
{
    EnqueueContextPost("/api/context/audit", std::move(wideJson), false, false);
}
