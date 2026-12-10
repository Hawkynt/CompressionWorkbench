/* Automated System Recovery is absent: every call fails. */
#include <windows.h>

BOOL WINAPI AsrCreateStateFileW(PCWSTR path, PCWSTR provider, BOOL autoExtend, PCWSTR criticalVolumes, DWORD_PTR *context) { SetLastError(ERROR_NOT_SUPPORTED); return FALSE; }
BOOL WINAPI AsrAddSifEntryW(DWORD_PTR context, PCWSTR section, PCWSTR entry) { SetLastError(ERROR_NOT_SUPPORTED); return FALSE; }
BOOL WINAPI AsrFreeContext(DWORD_PTR *context) { return TRUE; }
BOOL WINAPI AsrRestorePlugPlayRegistryData(HKEY source, HKEY destination, DWORD flags, PVOID reserved) { SetLastError(ERROR_NOT_SUPPORTED); return FALSE; }
