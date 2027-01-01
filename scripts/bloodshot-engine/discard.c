// Stands in for CreateFileW in a film's program. Windows' sandbox (AppContainer) refuses the NUL device, which Blood opens
// whenever it starts another program, such as FFmpeg. When it is refused, a read gets a pipe already at its end, and a write
// a temporary file that is deleted once it is closed. Every other call goes to Windows unchanged.
#define WIN32_LEAN_AND_MEAN
#define _KERNEL32_
#include <windows.h>

typedef HANDLE(WINAPI *Open)(LPCWSTR, DWORD, DWORD, LPSECURITY_ATTRIBUTES, DWORD, DWORD, HANDLE);

static BOOL IsNul(LPCWSTR name) {
  if (!name) return FALSE;
  if (!wcsncmp(name, L"\\\\.\\", 4) || !wcsncmp(name, L"\\\\?\\", 4)) name += 4;
  return !lstrcmpiW(name, L"NUL");
}

static HANDLE AtItsEnd(LPSECURITY_ATTRIBUTES security) {
  HANDLE read, write;
  if (!CreatePipe(&read, &write, security, 0)) return INVALID_HANDLE_VALUE;
  CloseHandle(write);
  return read;
}

static HANDLE Discarded(Open open, DWORD access, LPSECURITY_ATTRIBUTES security) {
  WCHAR folder[MAX_PATH + 1], file[MAX_PATH + 1];
  if (!GetTempPathW(MAX_PATH + 1, folder) || !GetTempFileNameW(folder, L"nul", 0, file)) return INVALID_HANDLE_VALUE;
  return open(file, access | DELETE, FILE_SHARE_READ | FILE_SHARE_WRITE | FILE_SHARE_DELETE, security, CREATE_ALWAYS, FILE_ATTRIBUTE_TEMPORARY | FILE_FLAG_DELETE_ON_CLOSE, NULL);
}

HANDLE WINAPI CreateFileW(LPCWSTR name, DWORD access, DWORD share, LPSECURITY_ATTRIBUTES security, DWORD creation, DWORD flags, HANDLE like) {
  static Open open;
  if (!open) open = (Open)(void *)GetProcAddress(GetModuleHandleW(L"kernel32.dll"), "CreateFileW");
  HANDLE opened = open(name, access, share, security, creation, flags, like);
  if (opened != INVALID_HANDLE_VALUE || GetLastError() != ERROR_ACCESS_DENIED || !IsNul(name)) return opened;
  return access & (GENERIC_WRITE | FILE_WRITE_DATA | FILE_APPEND_DATA) ? Discarded(open, access, security) : AtItsEnd(security);
}

// What code compiled against Windows' headers calls through.
Open __imp_CreateFileW = CreateFileW;
