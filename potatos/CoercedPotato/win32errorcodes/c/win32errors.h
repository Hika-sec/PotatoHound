#ifndef WIN32ERRORS_H
#define WIN32ERRORS_H

#ifdef __cplusplus
extern "C" {
#endif

const wchar_t* lookup_error_with_nameW(long result);

#ifdef __cplusplus
}
#endif

#endif // WIN32ERRORS_H
