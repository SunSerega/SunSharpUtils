using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics.CodeAnalysis;
using System.Linq;
using System.Runtime.InteropServices;

using SunSharpUtils.Ext.Array;
using SunSharpUtils.Ext.Linq;
using SunSharpUtils.Ext.Objects;

namespace SunSharpUtils.WinSvc;

/// <summary>
/// Mostly stolen from here:<br/>
/// https://github.com/murrayju/CreateProcessAsUser/blob/master/ProcessExtensions/ProcessExtensions.cs
/// </summary>
public static class RunAsUser
{

    /// <summary>
    /// Runs an action with temporary list of user tokens for each of the active desktop sessions
    /// </summary>
    /// <param name="act"></param>
    /// <exception cref="Win32Exception"></exception>
    /// <exception cref="InvalidOperationException"></exception>
    public static void UseCurrentUserTokens(Action<UserToken[]> act)
    {

        if (!WinApi.WTSEnumerateSessionsW(IntPtr.Zero, 0, 1, out var pSessionInfo, out var pCount))
            throw new Win32Exception();
        var sessions = new LambdaDisposable(() => WinApi.WTSFreeMemory(pSessionInfo)).Using(_ =>
        {
            return ArrayExt.Generate((Int32)pCount, i =>
            {
                var ptr = pSessionInfo + i * Marshal.SizeOf<WinApi.WTS_SESSION_INFOW>();
                return Marshal.PtrToStructure<WinApi.WTS_SESSION_INFOW>(ptr);
            });
        });
        Prompt.Notify($"Found {pCount} sessions: {sessions.Select(s => $"[{s.SessionId}]'{s.pWinStationName}'=>{s.State}").JoinToString("; ")}");

        var active_session_ids = new List<UInt32>(sessions.Length);
        foreach (var s in sessions)
        {
            if (s.State == WinApi.WTS_CONNECTSTATE_CLASS.Active)
                active_session_ids.Add(s.SessionId);
        }

        if (active_session_ids.Count == 0)
        {
            // Console terminal is current PC
            // If there is an RDP connection to the PC, its console session is "Connected" instead of "Active", and we cannot use WTSQueryUserToken
            // https://learn.microsoft.com/en-us/windows/win32/termserv/consoles-vs-terminals
            var main_console_session_id = WinApi.WTSGetActiveConsoleSessionId();
            throw new InvalidOperationException($"There are no active sessions at the moment. Could maybe use the main console session id: {main_console_session_id:X}");
        }

        var user_tokens = new List<UserToken>(active_session_ids.Count);
        using var final_user_tokens_disposer = new LambdaDisposable(() =>
        {
            foreach (var token in user_tokens)
            {
                if (!WinApi.CloseHandle(token.ph_token))
                    Err.Handle(new Win32Exception());
            }
        });

        foreach (var session_id in active_session_ids)
        {
            if (!WinApi.WTSQueryUserToken(session_id, out var impersonation_token))
                throw new Win32Exception();
            using var impersonation_token_disposer = new LambdaDisposable(() =>
            {
                if (WinApi.CloseHandle(impersonation_token))
                    return;
                Err.Handle(new Win32Exception());
            });

            if (!WinApi.DuplicateTokenEx(impersonation_token, 0, IntPtr.Zero, WinApi.SECURITY_IMPERSONATION_LEVEL.SecurityImpersonation, WinApi.TOKEN_TYPE.TokenPrimary, out var primary_token))
                throw new Win32Exception();

            user_tokens.Add(new(primary_token));
        }

        act.Invoke(user_tokens.ToArray());
    }

    /// <summary>
    /// Uses user token to start an executable under this user
    /// </summary>
    /// <param name="user"></param>
    /// <param name="exe_file_path">Must either be full path, or null (with exe path resolved from the first arg)</param>
    /// <param name="exe_args"></param>
    /// <param name="working_dir"></param>
    /// <exception cref="Win32Exception"></exception>
    public static void StartProcess(UserToken user, String? exe_file_path, String? exe_args, String? working_dir)
    {
        var flags = WinApi.CREATE_PROCESS_FLAGS.CREATE_UNICODE_ENVIRONMENT | WinApi.CREATE_PROCESS_FLAGS.CREATE_NEW_CONSOLE;

        if (!WinApi.CreateEnvironmentBlock(out var env, user.ph_token, bInherit: false))
            throw new Win32Exception();
        using var env_disposer = new LambdaDisposable(() =>
        {
            if (!WinApi.DestroyEnvironmentBlock(env))
                Err.Handle(new Win32Exception());
        });

        // CreateProcessAsUserW only resolves PATH if exe_file_path is null
        // - But for now I think it's best I specify full path every time
        //exe_args = $"\"{exe_file_path}\" {exe_args}";
        //exe_file_path = null!;

        var startup_info = new WinApi.STARTUPINFOW()
        {
            dwFlags = WinApi.STARTUPINFOW.STARTF.NONE,
            lpDesktop = @"winsta0\default",
        };
        if (!WinApi.CreateProcessAsUserW(user.ph_token, exe_file_path, exe_args, IntPtr.Zero, IntPtr.Zero, false, flags, env, working_dir, in startup_info, out var process_info))
            throw new Win32Exception();
        using var process_disposer = new LambdaDisposable(() =>
        {
            if (!WinApi.CloseHandle(process_info.hThread))
                Err.Handle(new Win32Exception());
            if (!WinApi.CloseHandle(process_info.hProcess))
                Err.Handle(new Win32Exception());
        });

        Prompt.Notify($"Started process {process_info.dwProcessId:X} under user {user}");
    }

    /// <summary>
    /// </summary>
    public readonly struct UserToken
    {
        internal readonly IntPtr ph_token;
        internal UserToken(IntPtr ph_token) => this.ph_token = ph_token;
        /// <summary>
        /// </summary>
        public override String ToString() => $"{nameof(UserToken)}[0x{this.ph_token:X}]";
    }

    [SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "API names")]
    [SuppressMessage("Interoperability", "SYSLIB1054:Use 'LibraryImportAttribute' instead of 'DllImportAttribute' to generate P/Invoke marshalling code at compile time", Justification = "[LibraryImport] is a stub")]
    private static class WinApi
    {

        [DllImport("Kernel32.dll")]
        public static extern UInt32 WTSGetActiveConsoleSessionId();

        [DllImport("Wtsapi32.dll", SetLastError = true)]
        public static extern Boolean WTSEnumerateSessionsW(IntPtr hServer, UInt32 Reserved, UInt32 Version, out IntPtr pSessionInfo, out UInt32 pCount);

        [DllImport("Wtsapi32.dll")]
        public static extern void WTSFreeMemory(IntPtr pMemory);

        [DllImport("Wtsapi32.dll", SetLastError = true)]
        public static extern Boolean WTSQueryUserToken(UInt32 SessionId, out IntPtr hToken);

        [DllImport("Kernel32.dll", SetLastError = true)]
        public static extern Boolean CloseHandle(IntPtr hObject);

        [DllImport("Advapi32.dll", SetLastError = true)]
        public static extern Boolean DuplicateTokenEx(IntPtr hExistingToken, UInt32 dwDesiredAccess, IntPtr lpTokenAttributes, SECURITY_IMPERSONATION_LEVEL ImpersonationLevel, TOKEN_TYPE TokenType, out IntPtr phNewToken);

        [DllImport("Userenv.dll", SetLastError = true)]
        public static extern Boolean CreateEnvironmentBlock(out IntPtr environment, IntPtr hToken, Boolean bInherit);

        [DllImport("Userenv.dll", SetLastError = true)]
        public static extern Boolean DestroyEnvironmentBlock(IntPtr environment);

        [DllImport("Advapi32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
        public static extern Boolean CreateProcessAsUserW(
            IntPtr hToken,
            String? lpApplicationName,
            String? lpCommandLine,
            IntPtr lpProcessAttributes,
            IntPtr lpThreadAttributes,
            Boolean bInheritHandles,
            CREATE_PROCESS_FLAGS dwCreationFlags,
            IntPtr lpEnvironment,
            String? lpCurrentDirectory,
            in STARTUPINFOW startupInfo,
            out PROCESS_INFORMATION processInformation
        );

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct WTS_SESSION_INFOW
        {
            public UInt32 SessionId;
            public String pWinStationName;
            public WTS_CONNECTSTATE_CLASS State;
        }

        public enum WTS_CONNECTSTATE_CLASS
        {
            Active,
            Connected,
            ConnectQuery,
            Shadow,
            Disconnected,
            Idle,
            Listen,
            Reset,
            Down,
            Init
        }

        public enum SECURITY_IMPERSONATION_LEVEL
        {
            SecurityAnonymous,
            SecurityIdentification,
            SecurityImpersonation,
            SecurityDelegation
        }

        public enum TOKEN_TYPE
        {
            TokenPrimary = 1,
            TokenImpersonation
        }

        public enum CREATE_PROCESS_FLAGS : UInt32
        {
            CREATE_BREAKAWAY_FROM_JOB = 0x01000000,
            CREATE_DEFAULT_ERROR_MODE = 0x04000000,
            CREATE_NEW_CONSOLE = 0x00000010,
            CREATE_NEW_PROCESS_GROUP = 0x00000200,
            CREATE_NO_WINDOW = 0x08000000,
            CREATE_PROTECTED_PROCESS = 0x00040000,
            CREATE_PRESERVE_CODE_AUTHZ_LEVEL = 0x02000000,
            CREATE_SECURE_PROCESS = 0x00400000,
            CREATE_SEPARATE_WOW_VDM = 0x00000800,
            CREATE_SHARED_WOW_VDM = 0x00001000,
            CREATE_SUSPENDED = 0x00000004,
            CREATE_UNICODE_ENVIRONMENT = 0x00000400,
            DEBUG_ONLY_THIS_PROCESS = 0x00000002,
            DEBUG_PROCESS = 0x00000001,
            DETACHED_PROCESS = 0x00000008,
            EXTENDED_STARTUPINFO_PRESENT = 0x00080000,
            INHERIT_PARENT_AFFINITY = 0x00010000
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct STARTUPINFOW()
        {
            public UInt32 cb = (UInt32)Marshal.SizeOf<STARTUPINFOW>();
            public IntPtr lpReserved;
            public String? lpDesktop;
            public String? lpTitle;
            public UInt32 dwX;
            public UInt32 dwY;
            public UInt32 dwXSize;
            public UInt32 dwYSize;
            public UInt32 dwXCountChars;
            public UInt32 dwYCountChars;
            public UInt32 dwFillAttribute;
            public STARTF dwFlags;
            public UInt16 wShowWindow;
            public UInt16 cbReserved2;
            public IntPtr lpReserved2;
            public IntPtr hStdInput;
            public IntPtr hStdOutput;
            public IntPtr hStdError;

            [Flags]
            public enum STARTF : UInt32
            {
                NONE = 0,
                FORCEONFEEDBACK = 0x00000040,
                FORCEOFFFEEDBACK = 0x00000080,
                RUNFULLSCREEN = 0x00000020,
                TITLEISAPPID = 0x00001000,
                UNTRUSTEDSOURCE = 0x00008000,
                USECOUNTCHARS = 0x00000008,
                USEFILLATTRIBUTE = 0x00000010,
                USEHOTKEY = 0x00000200,
                USEPOSITION = 0x00000004,
                USESHOWWINDOW = 0x00000001,
                USESIZE = 0x00000002,
                USESTDHANDLES = 0x00000100,
            }

        }

        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public UInt32 dwProcessId;
            public UInt32 dwThreadId;
        }

    }

}
