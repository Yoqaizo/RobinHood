<#
    Runtime probe used by the integration tests. Loads a DEPLOYED steam_api(64).dll by full path in
    this process, calls SteamAPI_Init and asks the emulator itself for the persona name and SteamID.
    Matching values prove that the engine actually read the configuration RobinHood wrote.

    Run with 64-bit Windows PowerShell for steam_api64.dll and with
    %WINDIR%\SysWOW64\WindowsPowerShell\v1.0\powershell.exe for 32-bit steam_api.dll.
    Output: one line  PROBE|init=<bool>|bits=<32|64>|name=<persona>|steamid=<id>   (or PROBE|error=...)
#>
param([Parameter(Mandatory = $true)][string]$DllPath)

$ErrorActionPreference = 'Stop'
try {
    Add-Type -TypeDefinition @'
using System;
using System.Runtime.InteropServices;
public static class SteamProbe
{
    [DllImport("kernel32", SetLastError = true, CharSet = CharSet.Unicode)] static extern IntPtr LoadLibraryW(string path);
    [DllImport("kernel32", CharSet = CharSet.Ansi)] static extern IntPtr GetProcAddress(IntPtr h, string name);

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate bool InitFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate void ShutdownFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr AccessorFn();
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate IntPtr NameFn(IntPtr self);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)] delegate ulong IdFn(IntPtr self);

    static T Fn<T>(IntPtr lib, string name) where T : class
    {
        IntPtr p = GetProcAddress(lib, name);
        if (p == IntPtr.Zero) throw new Exception("export missing: " + name);
        return (T)(object)Marshal.GetDelegateForFunctionPointer(p, typeof(T));
    }

    public static string Run(string dll)
    {
        IntPtr lib = LoadLibraryW(dll);
        if (lib == IntPtr.Zero) return "PROBE|error=LoadLibrary failed " + Marshal.GetLastWin32Error();
        bool ok = Fn<InitFn>(lib, "SteamAPI_Init")();
        string name = "", id = "";
        if (ok)
        {
            IntPtr friends = Fn<AccessorFn>(lib, "SteamAPI_SteamFriends_v017")();
            name = Marshal.PtrToStringAnsi(Fn<NameFn>(lib, "SteamAPI_ISteamFriends_GetPersonaName")(friends));
            IntPtr user = Fn<AccessorFn>(lib, "SteamAPI_SteamUser_v021")();
            id = Fn<IdFn>(lib, "SteamAPI_ISteamUser_GetSteamID")(user).ToString();
            try { Fn<ShutdownFn>(lib, "SteamAPI_Shutdown")(); } catch { }
        }
        return "PROBE|init=" + ok + "|bits=" + (IntPtr.Size * 8) + "|name=" + name + "|steamid=" + id;
    }
}
'@
    [Console]::Out.WriteLine([SteamProbe]::Run($DllPath))
    [Console]::Out.Flush()
    [Environment]::Exit(0)
}
catch {
    [Console]::Out.WriteLine('PROBE|error=' + $_.Exception.Message)
    [Environment]::Exit(1)
}
