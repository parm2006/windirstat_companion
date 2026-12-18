// WinDirStat - Windows Directory Statistics
// Copyright © WinDirStat Team
//
// SPDX-License-Identifier: GPL-3.0-or-later
// Distributed WITHOUT ANY WARRANTY; see LICENSE.md for details.

#pragma once

#include "UiWindow.h"

class CAiSplitterBar final : public MessageTarget<CAiSplitterBar, CWnd>
{
public:
    static constexpr UINT ControlId = 0xE930;

    bool CreateBar(CWnd* parent);

    static std::span<const RouteEntry> Routes();

protected:
    bool OnEraseBkgnd(CDC*) { return true; }
    void OnPaint();
    void OnLButtonDown(UINT nFlags, CPoint pt);
    void OnLButtonUp(UINT nFlags, CPoint pt);
    void OnMouseMove(UINT nFlags, CPoint pt);
    void OnCaptureChanged(WindowRef pWnd);
    void OnCancelMode();
    bool OnSetCursor(WindowRef pWnd, UINT nHitTest, UINT message);

private:
    void StopTracking(bool accept);

    bool m_tracking = false;
    int m_dragStartScreenX = 0;
    int m_dragStartWidth = 420;
};

class CAiAgentPane final : public MessageTarget<CAiAgentPane, CWnd>
{
public:
    static constexpr UINT ControlId = 0xE931;
    static constexpr UINT WM_APP_AI_SERVER_READY = WM_APP + 0x201;
    static constexpr UINT WM_APP_AI_SERVER_FAILED = WM_APP + 0x202;
    static constexpr UINT WM_APP_AI_HOST_CMD = WM_APP + 0x203;

    CAiAgentPane();
    ~CAiAgentPane() override;

    bool CreatePane(CWnd* parent);
    void Shutdown();
    void FocusAgent();
    void NotifyParentMoved();
    bool ContainsWindow(HWND hWnd) const noexcept;
    bool IsBackendReady() const noexcept;

    void PostScanContextJson(std::wstring wideJson);
    void PostSelectionContextJson(std::wstring wideJson);
    void PostExplainContextJson(std::wstring wideJson);
    void PostAuditContextJson(std::wstring wideJson);

    static std::span<const RouteEntry> Routes();

protected:
    bool OnEraseBkgnd(CDC*) { return true; }
    void OnPaint();
    void OnSize(UINT nType, int cx, int cy);
    void OnShowWindow(bool bShow, UINT nStatus);
    void OnSetFocus(WindowRef pOldWnd);
    void OnDestroy();
    LRESULT OnServerReady(WPARAM wParam, LPARAM lParam);
    LRESULT OnServerFailed(WPARAM wParam, LPARAM lParam);
    LRESULT OnHostCommand(WPARAM wParam, LPARAM lParam);

private:
    void InitializeWebView(std::uint16_t port);
    void SyncWebViewBounds();
    void EnqueueContextPost(const char* endpoint, std::wstring&& wideJson, bool coalesceScan, bool coalesceSelect);

    struct Impl;
    std::unique_ptr<Impl> m_impl;
};
