#define WIN32_LEAN_AND_MEAN
#define NOMINMAX
#include <windows.h>
#include <commctrl.h>
#include <algorithm>
#include <atomic>
#include <cwchar>
#include <string>
#include "mirror_window.h"

namespace {
const wchar_t window_class[] = L"PCAudioMirrorWindow";
enum { VolumeId = 102, PinMenuId = 0x1f10 };
enum { ShowVideo = WM_APP + 1, HideVideo, SyncVolume, ExitWindow };
constexpr int controls_height = 34;

HWND host, video, volume_label, volume_track, volume_readout;
HANDLE ui_thread, initialized;
HFONT font;
std::wstring window_title;
int initial_volume;
bool initial_pin, sized, fullscreen;
bool japanese_ui;
WINDOWPLACEMENT previous_placement = { sizeof(WINDOWPLACEMENT) };
LONG_PTR previous_style;

std::atomic<int> changed_volume(-1), changed_pin(-1);
std::atomic<bool> close_request(false);

int pixels(int size) {
    UINT dpi = GetDpiForWindow(host);
    return MulDiv(size, dpi ? dpi : 96, 96);
}

void show_volume(int level) {
    wchar_t text[8];
    swprintf(text, sizeof(text) / sizeof(*text), L"%d%%", level);
    SetWindowTextW(volume_readout, text);
}

void layout_controls() {
    RECT rect;
    GetClientRect(host, &rect);
    int y = std::max(0L, rect.bottom - pixels(controls_height));
    int track_left = pixels(46);
    int value_left = rect.right - pixels(54);
    MoveWindow(video, 0, 0, rect.right, y, TRUE);
    MoveWindow(volume_label, pixels(12), y + pixels(1), pixels(34), pixels(32), TRUE);
    MoveWindow(volume_track, track_left, y + pixels(6), std::max(1, value_left - track_left), pixels(23), TRUE);
    MoveWindow(volume_readout, value_left, y + pixels(1), pixels(42), pixels(32), TRUE);
    RECT strip = { 0, y, rect.right, rect.bottom };
    InvalidateRect(host, &strip, TRUE);
}

bool pin_window(bool enabled) {
    if (!SetWindowPos(host, enabled ? HWND_TOPMOST : HWND_NOTOPMOST, 0, 0, 0, 0,
                      SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE)) return false;
    CheckMenuItem(GetSystemMenu(host, FALSE), PinMenuId, MF_BYCOMMAND | (enabled ? MF_CHECKED : MF_UNCHECKED));
    const std::wstring title = enabled
        ? window_title + (japanese_ui ? L" · 常に手前に表示" : L" · 항상 위")
        : window_title;
    SetWindowTextW(host, title.c_str());
    return true;
}

void toggle_fullscreen() {
    if (fullscreen) {
        SetWindowLongPtrW(host, GWL_STYLE, previous_style);
        SetWindowPlacement(host, &previous_placement);
        SetWindowPos(host, nullptr, 0, 0, 0, 0,
                     SWP_FRAMECHANGED | SWP_NOMOVE | SWP_NOSIZE | SWP_NOZORDER | SWP_NOACTIVATE);
    } else {
        if (!GetWindowPlacement(host, &previous_placement)) return;
        MONITORINFO monitor = { sizeof(MONITORINFO) };
        if (!GetMonitorInfoW(MonitorFromWindow(host, MONITOR_DEFAULTTONEAREST), &monitor)) return;
        previous_style = GetWindowLongPtrW(host, GWL_STYLE);
        SetWindowLongPtrW(host, GWL_STYLE, previous_style & ~WS_OVERLAPPEDWINDOW);
        const RECT &r = monitor.rcMonitor;
        SetWindowPos(host, nullptr, r.left, r.top, r.right - r.left, r.bottom - r.top,
                     SWP_FRAMECHANGED | SWP_NOZORDER | SWP_NOACTIVATE);
    }
    fullscreen = !fullscreen;
}

void show_video(int width, int height) {
    if (IsWindowVisible(host)) return;
    if (!sized) {
        MONITORINFO monitor = { sizeof(MONITORINFO) };
        GetMonitorInfoW(MonitorFromWindow(host, MONITOR_DEFAULTTOPRIMARY), &monitor);
        const RECT &r = monitor.rcWork;
        int max_width = std::max(pixels(400), (int)(r.right - r.left) * 2 / 3);
        int max_height = std::max(pixels(320), (int)(r.bottom - r.top) * 3 / 4);
        int strip = pixels(controls_height);
        double scale = std::min(1.0, std::min((double)max_width / width, (double)(max_height - strip) / height));
        RECT bounds = { 0, 0, std::max(pixels(320), (int)(width * scale)), (int)(height * scale) + strip };
        AdjustWindowRectEx(&bounds, WS_OVERLAPPEDWINDOW, FALSE, 0);
        SetWindowPos(host, nullptr, r.left + pixels(48), r.top + pixels(56),
                     bounds.right - bounds.left, bounds.bottom - bounds.top, SWP_NOZORDER | SWP_NOACTIVATE);
        sized = true;
    }
    ShowWindow(host, SW_SHOWNOACTIVATE);
}

LRESULT CALLBACK host_proc(HWND window, UINT msg, WPARAM wparam, LPARAM lparam) {
    switch (msg) {
    case WM_SIZE:
        if (volume_readout && wparam != SIZE_MINIMIZED) layout_controls();
        return 0;
    case WM_GETMINMAXINFO: {
        auto *info = reinterpret_cast<MINMAXINFO *>(lparam);
        info->ptMinTrackSize.x = pixels(280);
        info->ptMinTrackSize.y = pixels(200);
        return 0;
    }
    case WM_PAINT: {
        PAINTSTRUCT paint;
        HDC dc = BeginPaint(window, &paint);
        RECT rect;
        GetClientRect(window, &rect);
        rect.top = std::max(0L, rect.bottom - pixels(controls_height));
        rect.bottom = rect.top + 1;
        FillRect(dc, &rect, GetSysColorBrush(COLOR_3DFACE));
        EndPaint(window, &paint);
        return 0;
    }
    case WM_CTLCOLORSTATIC:
        SetTextColor(reinterpret_cast<HDC>(wparam), GetSysColor(COLOR_WINDOWTEXT));
        SetBkColor(reinterpret_cast<HDC>(wparam), GetSysColor(COLOR_WINDOW));
        return reinterpret_cast<LRESULT>(GetSysColorBrush(COLOR_WINDOW));
    case WM_HSCROLL:
        if (reinterpret_cast<HWND>(lparam) == volume_track) {
            int level = (int)SendMessageW(volume_track, TBM_GETPOS, 0, 0);
            changed_volume = level;
            show_volume(level);
            return 0;
        }
        break;
    case WM_SYSCOMMAND:
        if ((wparam & 0xfff0) == PinMenuId) {
            bool enabled = !(GetWindowLongPtrW(window, GWL_EXSTYLE) & WS_EX_TOPMOST);
            if (pin_window(enabled)) changed_pin = enabled ? 1 : 0;
            return 0;
        }
        break;
    case ShowVideo:
        show_video((int)wparam, (int)lparam);
        return 0;
    case HideVideo:
        if (fullscreen) toggle_fullscreen();
        ShowWindow(window, SW_HIDE);
        return 0;
    case SyncVolume:
        if (changed_volume.load() < 0) {
            SendMessageW(volume_track, TBM_SETPOS, TRUE, wparam);
            show_volume((int)wparam);
        }
        return 0;
    case WM_CLOSE:
        if (fullscreen) toggle_fullscreen();
        ShowWindow(window, SW_HIDE);
        close_request = true;
        return 0;
    case ExitWindow:
        DestroyWindow(window);
        return 0;
    case WM_DESTROY:
        PostQuitMessage(0);
        return 0;
    }
    return DefWindowProcW(window, msg, wparam, lparam);
}

HWND make_control(const wchar_t *classname, const wchar_t *text, DWORD style, unsigned id = 0) {
    return CreateWindowExW(0, classname, text, WS_CHILD | WS_VISIBLE | style, 0, 0, 0, 0,
                           host, reinterpret_cast<HMENU>((UINT_PTR)id), GetModuleHandleW(nullptr), nullptr);
}

DWORD WINAPI window_thread(void *) {
    INITCOMMONCONTROLSEX common = { sizeof(common), ICC_BAR_CLASSES };
    InitCommonControlsEx(&common);
    WNDCLASSW klass = {};
    klass.lpfnWndProc = host_proc;
    klass.hInstance = GetModuleHandleW(nullptr);
    klass.hCursor = LoadCursorW(nullptr, MAKEINTRESOURCEW(32512));
    klass.hbrBackground = GetSysColorBrush(COLOR_WINDOW);
    klass.lpszClassName = window_class;
    if (RegisterClassW(&klass) || GetLastError() == ERROR_CLASS_ALREADY_EXISTS)
        host = CreateWindowExW(0, window_class, window_title.c_str(), WS_OVERLAPPEDWINDOW | WS_CLIPCHILDREN,
                               CW_USEDEFAULT, CW_USEDEFAULT, 540, 485, nullptr, nullptr, klass.hInstance, nullptr);
    if (host) {
        video = make_control(L"Static", L"", SS_BLACKRECT | WS_CLIPCHILDREN | WS_CLIPSIBLINGS);
        const wchar_t *volume_text = japanese_ui ? L"音量" : L"음량";
        volume_label = make_control(L"Static", volume_text, SS_LEFT | SS_CENTERIMAGE);
        volume_track = make_control(TRACKBAR_CLASSW, volume_text, TBS_NOTICKS | WS_TABSTOP, VolumeId);
        volume_readout = make_control(L"Static", L"", SS_RIGHT | SS_CENTERIMAGE);
        HMENU menu = GetSystemMenu(host, FALSE);
        if (!video || !volume_label || !volume_track || !volume_readout || !menu ||
            !InsertMenuW(menu, 0, MF_BYPOSITION | MF_STRING, PinMenuId,
                         japanese_ui ? L"常に手前に表示" : L"항상 위")) {
            DestroyWindow(host);
            host = video = nullptr;
        } else {
            NONCLIENTMETRICSW metrics = { sizeof(metrics) };
            if (SystemParametersInfoW(SPI_GETNONCLIENTMETRICS, sizeof(metrics), &metrics, 0))
                font = CreateFontIndirectW(&metrics.lfMessageFont);
            if (font) {
                for (HWND item : { volume_label, volume_readout })
                    SendMessageW(item, WM_SETFONT, reinterpret_cast<WPARAM>(font), FALSE);
            }
            SendMessageW(volume_track, TBM_SETRANGE, FALSE, MAKELPARAM(0, 100));
            SendMessageW(volume_track, TBM_SETPAGESIZE, 0, 5);
            SendMessageW(volume_track, TBM_SETPOS, TRUE, initial_volume);
            pin_window(initial_pin);
            show_volume(initial_volume);
            layout_controls();
        }
    }
    SetEvent(initialized);
    if (host) {
        MSG message;
        while (GetMessageW(&message, nullptr, 0, 0) > 0) {
            if ((message.message == WM_SYSKEYDOWN && message.wParam == VK_RETURN && (message.lParam & (1L << 29)))
                || (fullscreen && message.message == WM_KEYDOWN && message.wParam == VK_ESCAPE)) {
                if (!(message.lParam & (1L << 30))) toggle_fullscreen();
                continue;
            }
            if (!IsDialogMessageW(host, &message)) {
                TranslateMessage(&message);
                DispatchMessageW(&message);
            }
        }
    }
    if (font) DeleteObject(font);
    return 0;
}
}

uintptr_t mirror_window_start(const char *title, int volume, bool pinned, bool japanese) {
    // Use the same DPI awareness for this window and the renderer's child window.
    SetProcessDPIAware();
    int size = MultiByteToWideChar(CP_UTF8, 0, title, -1, nullptr, 0);
    if (!size) return 0;
    window_title.resize(size);
    if (!MultiByteToWideChar(CP_UTF8, 0, title, -1, &window_title[0], size)) return 0;
    window_title.pop_back();
    initial_volume = volume;
    initial_pin = pinned;
    japanese_ui = japanese;
    initialized = CreateEventW(nullptr, TRUE, FALSE, nullptr);
    if (!initialized) return 0;
    ui_thread = CreateThread(nullptr, 0, window_thread, nullptr, 0, nullptr);
    if (ui_thread) WaitForSingleObject(initialized, INFINITE);
    CloseHandle(initialized);
    return reinterpret_cast<uintptr_t>(video);
}

void mirror_window_show(int width, int height) {
    if (host) PostMessageW(host, ShowVideo, width > 0 ? width : 1280, height > 0 ? height : 720);
}

void mirror_window_hide(void) {
    if (host) PostMessageW(host, HideVideo, 0, 0);
}

void mirror_window_set_volume(int level) {
    if (host) PostMessageW(host, SyncVolume, level, 0);
}

mirror_changes_t mirror_window_take_changes(void) {
    return { changed_volume.exchange(-1), changed_pin.exchange(-1), close_request.exchange(false) };
}

void mirror_window_stop(void) {
    if (!ui_thread) return;
    if (host) PostMessageW(host, ExitWindow, 0, 0);
    WaitForSingleObject(ui_thread, INFINITE);
    CloseHandle(ui_thread);
    ui_thread = nullptr;
    host = video = nullptr;
}
