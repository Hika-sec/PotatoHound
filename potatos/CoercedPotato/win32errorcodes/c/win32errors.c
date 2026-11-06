#include <windows.h>
#include "win32errors.h"

static wchar_t s_errorBuffer[512];

const wchar_t* lookup_error_with_nameW(long result) {
    DWORD dwResult = (DWORD)result;
    DWORD chars = FormatMessageW(
        FORMAT_MESSAGE_FROM_SYSTEM | FORMAT_MESSAGE_IGNORE_INSERTS,
        NULL,
        dwResult,
        MAKELANGID(LANG_NEUTRAL, SUBLANG_DEFAULT),
        s_errorBuffer,
        sizeof(s_errorBuffer) / sizeof(wchar_t),
        NULL
    );

    if (chars == 0) {
        wsprintfW(s_errorBuffer, L"Error code 0x%08X (%ld)", dwResult, result);
    } else {
        // Strip trailing \r\n
        while (chars > 0 && (s_errorBuffer[chars - 1] == L'\r' || s_errorBuffer[chars - 1] == L'\n' || s_errorBuffer[chars - 1] == L' ')) {
            s_errorBuffer[--chars] = L'\0';
        }
    }

    return s_errorBuffer;
}
