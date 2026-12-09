using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;

using Microsoft.Win32.SafeHandles;

using SunSharpUtils.Ext.Array;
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
    public static async Task UseCurrentUserTokens(Func<UserToken[], Task> act)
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
        //Prompt.Notify($"Found {pCount} sessions: {sessions.Select(s => $"[{s.SessionId}]'{s.pWinStationName}'=>{s.State}").JoinToString("; ")}");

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

        await act.Invoke(user_tokens.ToArray());
    }

    /// <summary>
    /// </summary>
    public readonly struct StartProcessConfig()
    {
        /// <summary>
        /// </summary>
        public String? ExeFullFilePath { get; init; } = null;
        /// <summary>
        /// </summary>
        public String? Arguments { get; init; } = null;
        /// <summary>
        /// </summary>
        public String? WorkingDir { get; init; } = null;
        /// <summary>
        /// </summary>
        public Boolean ShowWindow { get; init; } = true;
        /// <summary>
        /// </summary>
        public Boolean RedirectStdIn { get; init; } = false;
        /// <summary>
        /// </summary>
        public Boolean RedirectStdOut { get; init; } = false;
        /// <summary>
        /// </summary>
        public Boolean RedirectStdErr { get; init; } = false;
    }
    /// <summary>
    /// Uses user token to start an executable under this user
    /// </summary>
    /// <param name="user"></param>
    /// <param name="config"></param>
    /// <exception cref="Win32Exception"></exception>
    public static LaunchedProcess StartProcess(UserToken user, StartProcessConfig config)
    {
        var flags = WinApi.CREATE_PROCESS_FLAGS.CREATE_UNICODE_ENVIRONMENT;
        if (config.ShowWindow)
            flags |= WinApi.CREATE_PROCESS_FLAGS.CREATE_NEW_CONSOLE;
        else
            flags |= WinApi.CREATE_PROCESS_FLAGS.CREATE_NO_WINDOW;

        if (!WinApi.CreateEnvironmentBlock(out var env, user.ph_token, bInherit: false))
            throw new Win32Exception();
        using var env_disposer = new LambdaDisposable(() =>
        {
            if (!WinApi.DestroyEnvironmentBlock(env))
                Err.Handle(new Win32Exception());
        });

        var (std_in_read, std_in_write) = config.RedirectStdIn ? CreateInheritablePipe() : default;
        using var std_in_disposer = new LambdaDisposable(() =>
        {
            if (std_in_read != IntPtr.Zero)
                Err.HandleDuring(() => WinApiWrapped.CloseHandle(std_in_read));
            if (std_in_write != IntPtr.Zero)
                Err.HandleDuring(() => WinApiWrapped.CloseHandle(std_in_write));
        });
        var (std_out_read, std_out_write) = config.RedirectStdOut ? CreateInheritablePipe() : default;
        using var std_out_disposer = new LambdaDisposable(() =>
        {
            if (std_out_read != IntPtr.Zero)
                Err.HandleDuring(() => WinApiWrapped.CloseHandle(std_out_read));
            if (std_out_write != IntPtr.Zero)
                Err.HandleDuring(() => WinApiWrapped.CloseHandle(std_out_write));
        });
        var (std_err_read, std_err_write) = config.RedirectStdErr ? CreateInheritablePipe() : default;
        using var std_err_disposer = new LambdaDisposable(() =>
        {
            if (std_err_read != IntPtr.Zero)
                Err.HandleDuring(() => WinApiWrapped.CloseHandle(std_err_read));
            if (std_err_write != IntPtr.Zero)
                Err.HandleDuring(() => WinApiWrapped.CloseHandle(std_err_write));
        });

        // Prevent the child process from inheriting pipe handle of this processes side
        if (config.RedirectStdIn)
            WinApiWrapped.SetHandleInformation(std_in_write, WinApi.HANDLE_FLAGS.INHERIT, 0);
        if (config.RedirectStdOut)
            WinApiWrapped.SetHandleInformation(std_out_read, WinApi.HANDLE_FLAGS.INHERIT, 0);
        if (config.RedirectStdErr)
            WinApiWrapped.SetHandleInformation(std_err_read, WinApi.HANDLE_FLAGS.INHERIT, 0);

        var startup_info = new WinApi.STARTUPINFOW()
        {
            dwFlags = WinApi.STARTUPINFOW.STARTF.USESTDHANDLES | WinApi.STARTUPINFOW.STARTF.USESHOWWINDOW,
            wShowWindow = config.ShowWindow ? WinApi.STARTUPINFOW.SHOWWINDOW.SHOW : WinApi.STARTUPINFOW.SHOWWINDOW.HIDE,
            lpDesktop = @"winsta0\default",
            hStdInput = std_in_read,
            hStdOutput = std_out_write,
            hStdError = std_err_write,
        };
        if (!WinApi.CreateProcessAsUserW(
            user.ph_token, config.ExeFullFilePath, config.Arguments,
            IntPtr.Zero, IntPtr.Zero, bInheritHandles: true, flags,
            env, config.WorkingDir, in startup_info, out var process_info
        ))
            throw new Win32Exception();
        using var process_disposer = new LambdaDisposable(() =>
        {
            if (process_info.hThread != IntPtr.Zero)
                Err.HandleDuring(() => WinApiWrapped.CloseHandle(process_info.hThread));
            if (process_info.hProcess != IntPtr.Zero)
                Err.HandleDuring(() => WinApiWrapped.CloseHandle(process_info.hProcess));
        });

        if (config.RedirectStdIn)
        {
            WinApiWrapped.CloseHandle(std_in_read);
            std_in_read = default;
        }
        if (config.RedirectStdOut)
        {
            WinApiWrapped.CloseHandle(std_out_write);
            std_out_write = default;
        }
        if (config.RedirectStdErr)
        {
            WinApiWrapped.CloseHandle(std_err_write);
            std_err_write = default;
        }

        var std_in_stream = config.RedirectStdIn ? new FileStream(new SafeFileHandle(std_in_write, true), FileAccess.Write) : null;
        using var std_in_stream_disposer = new LambdaDisposable(() => std_in_stream?.Dispose());
        std_in_write = default;

        var std_out_stream = config.RedirectStdOut ? new FileStream(new SafeFileHandle(std_out_read, true), FileAccess.Read) : null;
        using var std_out_stream_disposer = new LambdaDisposable(() => std_out_stream?.Dispose());
        std_out_read = default;

        var std_err_stream = config.RedirectStdErr ? new FileStream(new SafeFileHandle(std_err_read, true), FileAccess.Read) : null;
        using var std_err_stream_disposer = new LambdaDisposable(() => std_err_stream?.Dispose());
        std_err_read = default;

        var proc = new LaunchedProcess(process_info.dwProcessId)
        {
            StdIn = std_in_stream,
            StdOut = std_out_stream,
            StdErr = std_err_stream,
        };
        std_in_stream = null;
        std_out_stream = null;
        std_err_stream = null;

        //Prompt.Notify($"Started process {process_info.dwProcessId:X} under user {user}");
        return proc;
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

    /// <summary>
    /// </summary>
    public sealed class LaunchedProcess : IDisposable
    {
        /// <summary>
        /// </summary>
        public Process NetProcess { get; }
        /// <summary>
        /// </summary>
        public FileStream? StdIn { get; internal init; }
        /// <summary>
        /// </summary>
        public FileStream? StdOut { get; internal init; }
        /// <summary>
        /// </summary>
        public FileStream? StdErr { get; internal init; }

        internal LaunchedProcess(UInt32 id)
        {
            this.NetProcess = Process.GetProcessById((Int32)id);
            this.NetProcess.EnableRaisingEvents = true;
        }

        /// <summary>
        /// </summary>
        public void Dispose()
        {
            if (!this.NetProcess.HasExited)
                this.NetProcess.Kill(entireProcessTree: true);
            this.NetProcess.Dispose();
            this.StdIn?.Dispose();
            this.StdOut?.Dispose();
            this.StdErr?.Dispose();
        }
    }

    private static (IntPtr read, IntPtr write) CreateInheritablePipe()
    {
        if (!WinApi.CreatePipe(out var read, out var write, new() { bInheritHandle = true }, 0))
            throw new Win32Exception();
        return (read, write);
    }

    private static class WinApiWrapped
    {

        public static void CloseHandle(IntPtr handle)
        {
            if (!WinApi.CloseHandle(handle))
                throw new Win32Exception();
        }

        public static void SetHandleInformation(IntPtr handle, WinApi.HANDLE_FLAGS mask, WinApi.HANDLE_FLAGS flags)
        {
            if (!WinApi.SetHandleInformation(handle, mask, flags))
                throw new Win32Exception();
        }

    }

    [SuppressMessage("Style", "IDE1006:Naming Styles", Justification = "API names")]
    [SuppressMessage("Interoperability", "SYSLIB1054:Use 'LibraryImportAttribute' instead of 'DllImportAttribute' to generate P/Invoke marshalling code at compile time", Justification = "[LibraryImport] is a stub")]
    private static class WinApi
    {

        #region Functions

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

        [DllImport("Kernel32.dll", SetLastError = true)]
        public static extern Boolean CreatePipe(
            out IntPtr readPipe,
            out IntPtr writePipe,
            in SECURITY_ATTRIBUTES pipeAttributes,
            UInt32 nSize
        );

        [DllImport("Kernel32.dll", SetLastError = true)]
        public static extern Boolean SetHandleInformation(
            IntPtr hObject,
            HANDLE_FLAGS dwMask,
            HANDLE_FLAGS dwFlags
        );

        #endregion

        #region Types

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
            public SHOWWINDOW wShowWindow;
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

            public enum SHOWWINDOW : UInt16
            {
                HIDE = 0,
                NORMAL = 1,
                SHOWMINIMIZED = 2,
                MAXIMIZE = 3,
                SHOWNOACTIVATE = 4,
                SHOW = 5,
                MINIMIZE = 6,
                SHOWMINNOACTIVE = 7,
                SHOWNA = 8,
                RESTORE = 9,
                //SHOWDEFAULT = 10, // Not valid for STARTUPINFOW
                FORCEMINIMIZE = 11
            }

        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct PROCESS_INFORMATION
        {
            public IntPtr hProcess;
            public IntPtr hThread;
            public UInt32 dwProcessId;
            public UInt32 dwThreadId;
        }

        [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
        public struct SECURITY_ATTRIBUTES()
        {
            public UInt32 nLength = (UInt32)Marshal.SizeOf<SECURITY_ATTRIBUTES>();
            public IntPtr lpSecurityDescriptor;
            public Boolean bInheritHandle;
        }

        [Flags]
        public enum HANDLE_FLAGS : UInt32
        {
            NONE = 0,
            INHERIT = 0x00000001,
            PROTECT_FROM_CLOSE = 0x00000002
        }

        #endregion

    }

}
