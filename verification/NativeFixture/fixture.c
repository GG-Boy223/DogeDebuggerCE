#include <windows.h>

__declspec(dllexport) volatile LONG Command = 0;
__declspec(dllexport) volatile LONG Completed = 0;
__declspec(dllexport) volatile LONG Handled = 0;
__declspec(dllexport) __declspec(align(8)) volatile LONG64 Counter = 0;
__declspec(dllexport) unsigned char ScanBytes[1048704];
__declspec(dllexport) void* ScanPointer = &ScanBytes[64];
__declspec(dllexport) void* ScanPointer2 = &ScanPointer;

__declspec(dllexport) __declspec(noinline) LONG ReadCounter(void)
{
    return (LONG)Counter;
}

__declspec(dllexport) __declspec(noinline) LONG64 Leaf(LONG64 value)
{
    InterlockedIncrement64(&Counter);
    return value + Counter;
}

__declspec(dllexport) __declspec(noinline) LONG64 Nested(LONG64 value)
{
    volatile LONG64 locals[16];
    locals[0] = value;
    locals[15] = Leaf(locals[0]);
    return locals[15] + 1;
}

static DWORD WINAPI Worker(void* unused)
{
    (void)unused;
    for (int index = 0; index < 16; ++index) Nested(index);
    return 0;
}

static DWORD WINAPI StressWorker(void* startEvent)
{
    WaitForSingleObject((HANDLE)startEvent, INFINITE);
    for (int index = 0; index < 64; ++index) Leaf(index);
    return 0;
}

int main(void)
{
    OutputDebugStringW(L"Doge fixture: Unicode 中文 ready");
    for (;;)
    {
        LONG command = InterlockedExchange(&Command, 0);
        if (command == 9) return 0;
        if (command == 1) Nested(7);
        if (command == 2)
        {
            __try { RaiseException(0xE0424242, 0, 0, 0); }
            __except (EXCEPTION_EXECUTE_HANDLER) { InterlockedIncrement(&Handled); }
        }
        if (command == 3)
        {
            HANDLE workers[4];
            for (int index = 0; index < 4; ++index)
                workers[index] = CreateThread(0, 0, Worker, 0, 0, 0);
            WaitForMultipleObjects(4, workers, TRUE, INFINITE);
            for (int index = 0; index < 4; ++index) CloseHandle(workers[index]);
        }
        if (command == 4) DebugBreak();
        if (command == 5)
        {
            for (int index = 0; index < 8; ++index) ReadCounter();
        }
        if (command == 6) ++ScanBytes[8192];
        if (command == 7)
        {
            HANDLE startEvent = CreateEventW(0, TRUE, FALSE, 0);
            HANDLE workers[8];
            for (int index = 0; index < 8; ++index)
                workers[index] = CreateThread(0, 0, StressWorker, startEvent, 0, 0);
            SetEvent(startEvent);
            WaitForMultipleObjects(8, workers, TRUE, INFINITE);
            for (int index = 0; index < 8; ++index) CloseHandle(workers[index]);
            CloseHandle(startEvent);
        }
        if (command != 0) InterlockedIncrement(&Completed);
        Sleep(5);
    }
}
