#include <windows.h>

namespace
{
    constexpr ULONGLONG ArmLifetimeMs = 160;

    HHOOK messageHook;
    HWND gameWindow;
    ULONGLONG armedUntil;
    bool pendingOpen;
    bool consumedDown;

    void FilterReturn(MSG& message, bool mayOpen)
    {
        if (message.hwnd != gameWindow || message.wParam != VK_RETURN)
            return;

        if (message.message == WM_KEYDOWN)
        {
            const bool repeated = (message.lParam & (1L << 30)) != 0;
            if (!repeated)
            {
                consumedDown = mayOpen;
                pendingOpen |= consumedDown;
            }
            if (!consumedDown)
                return;
        }
        else if (message.message == WM_KEYUP && consumedDown)
        {
            consumedDown = false;
        }
        else
        {
            return;
        }

        // Remove the key before TranslateMessage can turn it into a textbox submit.
        message.message = WM_NULL;
        message.wParam = 0;
        message.lParam = 0;
    }

    LRESULT CALLBACK OnGetMessage(int code, WPARAM mode, LPARAM data)
    {
        if (code == HC_ACTION && mode == PM_REMOVE)
        {
            auto& message = *reinterpret_cast<MSG*>(data);
            if (message.hwnd == gameWindow && message.wParam == VK_RETURN)
            {
                const bool active = armedUntil && GetTickCount64() <= armedUntil && GetForegroundWindow() == gameWindow;
                FilterReturn(message, active);
            }
        }
        return CallNextHookEx(nullptr, code, mode, data);
    }
}

// These Lua C functions need no Lua API imports. Poll yields its single true
// argument on an opening press and yields no result at other times.
extern "C" __declspec(dllexport) int __cdecl as_chat_poll(void*)
{
    const HWND foreground = GetForegroundWindow();
    DWORD process = 0;
    const DWORD thread = foreground ? GetWindowThreadProcessId(foreground, &process) : 0;
    if (thread != GetCurrentThreadId() || process != GetCurrentProcessId())
    {
        armedUntil = 0;
        pendingOpen = false;
        return 0;
    }

    if (gameWindow != foreground)
    {
        gameWindow = foreground;
        pendingOpen = false;
        consumedDown = false;
    }
    if (!messageHook)
    {
        messageHook = SetWindowsHookExW(WH_GETMESSAGE, OnGetMessage, nullptr, thread);
        if (!messageHook)
            return 0;
    }

    armedUntil = GetTickCount64() + ArmLifetimeMs;
    const bool open = pendingOpen;
    pendingOpen = false;
    return open ? 1 : 0;
}

extern "C" __declspec(dllexport) int __cdecl as_chat_suspend(void*)
{
    armedUntil = 0;
    pendingOpen = false;
    return 0;
}

extern "C" __declspec(dllexport) int __cdecl as_chat_detach(void*)
{
    as_chat_suspend(nullptr);
    if (messageHook)
    {
        UnhookWindowsHookEx(messageHook);
        messageHook = nullptr;
    }
    gameWindow = nullptr;
    consumedDown = false;
    return 0;
}
