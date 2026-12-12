/*
 * RobinHood integration-test "game".
 *
 * Behaves like a real Steam game at start-up: it loads steam_api.dll / steam_api64.dll (matching its
 * own bitness) by name, so Windows resolves it from the game's own folder exactly as for a game that
 * imports it, then calls SteamAPI_Init and asks the emulator for the persona name and SteamID.
 *
 * It writes one line to stdout and to rh_launch_result.txt next to the exe:
 *   RESULT|bits=64|init=1|name=<persona>|steamid=<id>|dll=<full path of the steam_api it loaded>|exe=<own path>
 * Exit codes: 0 ok, 2 steam_api could not be loaded, 3 SteamAPI_Init failed, 4 missing export.
 *
 * Build (both architectures): tests\RobinHood.Tests\Integration\TestGame\build-testgame.ps1
 */
#define WIN32_LEAN_AND_MEAN
#include <windows.h>
#include <stdio.h>
#include <string.h>

#ifdef _WIN64
#define STEAM_API_DLL L"steam_api64.dll"
#define BITS 64
#else
#define STEAM_API_DLL L"steam_api.dll"
#define BITS 32
#endif

typedef int (__cdecl *PFN_Init)(void);
typedef void (__cdecl *PFN_Shutdown)(void);
typedef void *(__cdecl *PFN_Iface)(void);
typedef const char *(__cdecl *PFN_Name)(void *);
typedef unsigned long long (__cdecl *PFN_Id)(void *);

static char g_line[4096];

static void emit(const wchar_t *exeDir)
{
    wchar_t resultPath[MAX_PATH * 2];
    FILE *f = NULL;
    printf("%s\n", g_line);
    fflush(stdout);
    swprintf(resultPath, sizeof(resultPath) / sizeof(resultPath[0]), L"%s\\rh_launch_result.txt", exeDir);
    if (_wfopen_s(&f, resultPath, L"wb") == 0 && f) { fputs(g_line, f); fclose(f); }
}

int wmain(void)
{
    wchar_t exe[MAX_PATH] = {0}, exeDir[MAX_PATH] = {0}, dllPath[MAX_PATH] = {0};
    char exeU8[MAX_PATH * 3] = {0}, dllU8[MAX_PATH * 3] = {0};
    HMODULE h;
    PFN_Init init; PFN_Shutdown shutdown; PFN_Iface friendsIface, userIface; PFN_Name getName; PFN_Id getId;
    void *friends, *user;
    const char *name;
    unsigned long long id;
    int ok;
    wchar_t *slash;

    SetErrorMode(SEM_FAILCRITICALERRORS | SEM_NOOPENFILEERRORBOX | SEM_NOGPFAULTERRORBOX);
    GetModuleFileNameW(NULL, exe, MAX_PATH);
    wcscpy_s(exeDir, MAX_PATH, exe);
    slash = wcsrchr(exeDir, L'\\');
    if (slash) *slash = 0;
    WideCharToMultiByte(CP_UTF8, 0, exe, -1, exeU8, sizeof(exeU8), NULL, NULL);

    h = LoadLibraryW(STEAM_API_DLL);
    if (!h) {
        sprintf_s(g_line, sizeof(g_line), "RESULT|bits=%d|init=0|error=load_failed_%lu|exe=%s", BITS, GetLastError(), exeU8);
        emit(exeDir);
        return 2;
    }
    GetModuleFileNameW(h, dllPath, MAX_PATH);
    WideCharToMultiByte(CP_UTF8, 0, dllPath, -1, dllU8, sizeof(dllU8), NULL, NULL);

    init = (PFN_Init)GetProcAddress(h, "SteamAPI_Init");
    shutdown = (PFN_Shutdown)GetProcAddress(h, "SteamAPI_Shutdown");
    friendsIface = (PFN_Iface)GetProcAddress(h, "SteamAPI_SteamFriends_v017");
    userIface = (PFN_Iface)GetProcAddress(h, "SteamAPI_SteamUser_v021");
    getName = (PFN_Name)GetProcAddress(h, "SteamAPI_ISteamFriends_GetPersonaName");
    getId = (PFN_Id)GetProcAddress(h, "SteamAPI_ISteamUser_GetSteamID");
    if (!init || !friendsIface || !userIface || !getName || !getId) {
        sprintf_s(g_line, sizeof(g_line), "RESULT|bits=%d|init=0|error=missing_export|dll=%s|exe=%s", BITS, dllU8, exeU8);
        emit(exeDir);
        return 4;
    }

    ok = init();
    if (!ok) {
        sprintf_s(g_line, sizeof(g_line), "RESULT|bits=%d|init=0|error=init_failed|dll=%s|exe=%s", BITS, dllU8, exeU8);
        emit(exeDir);
        return 3;
    }
    friends = friendsIface();
    user = userIface();
    name = friends ? getName(friends) : "";
    id = user ? getId(user) : 0ULL;
    sprintf_s(g_line, sizeof(g_line), "RESULT|bits=%d|init=1|name=%s|steamid=%llu|dll=%s|exe=%s",
              BITS, name ? name : "", id, dllU8, exeU8);
    emit(exeDir);
    if (shutdown) shutdown();
    return 0;
}
