using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace Haa.Core.Maa;

public enum MaaStatus : int
{
    Invalid = 0,
    Pending = 1000,
    Running = 2000,
    Succeeded = 3000,
    Failed = 4000,
    Cancelled = 6000,
}

public enum MaaGlobalOption : int
{
    Invalid = 0,
    LogDir = 1,
    SaveDraw = 2,
    StdoutLevel = 4,
    ShowHitDraw = 5,
    DebugMode = 6,
    SaveOnError = 7,
    DrawQuality = 8,
}

public enum MaaCtrlOption : int
{
    Invalid = 0,
    ScreenshotTargetLongSide = 1,
    ScreenshotTargetShortSide = 2,
    ScreenshotUseRawSize = 3,
}

public enum MaaResOption : int
{
    Invalid = 0,
    InferenceDevice = 1,
    InferenceExecutionProvider = 2,
}

public enum MaaInferenceExecutionProvider : int
{
    Auto = 0,
    CPU = 1,
    DirectML = 2,
    WebGPU = 5,
}

/// <summary>
/// Raw UInt64 bitmask constants matching MaaFramework v6.0.0 ABI.
/// Never wrap in strict C#/Python enum validation: pass raw ulong directly to MaaAdbControllerCreate.
/// </summary>
public static class MaaAdbScreencapMethods
{
    public const ulong Null = 0;
    public const ulong EncodeToFileAndPull = 1UL << 0;
    public const ulong Encode = 1UL << 1;
    public const ulong RawWithGzip = 1UL << 2;
    public const ulong RawByNetcat = 1UL << 3;
    public const ulong MinicapDirect = 1UL << 4;
    public const ulong MinicapStream = 1UL << 5;
    public const ulong EmulatorExtras = 1UL << 6; // 64

    public const ulong All = ~0UL;
    public const ulong Default = All & ~RawByNetcat & ~MinicapDirect & ~MinicapStream;
}

public static class MaaAdbInputMethods
{
    public const ulong Null = 0;
    public const ulong AdbShell = 1UL << 0;
    public const ulong MinitouchAndAdbKey = 1UL << 1;
    public const ulong Maatouch = 1UL << 2;
    public const ulong EmulatorExtras = 1UL << 3;

    public const ulong All = ~0UL;
    public const ulong Default = All & ~EmulatorExtras;
}

[UnmanagedFunctionPointer(CallingConvention.Cdecl)]
public delegate void MaaEventCallback(
    nint handle,
    nint messageUtf8,
    nint detailsJsonUtf8,
    nint transArg);

/// <summary>
/// Thin P/Invoke surface (~35 C APIs) directly calling native MaaFramework.dll and MaaAgentClient.dll.
/// </summary>
public static partial class MaaNative
{
    private const string FrameworkDll = "MaaFramework";
    private const string AgentClientDll = "MaaAgentClient";

    private static readonly object ResolverLock = new();
    private static bool _resolverInstalled;
    private static readonly List<string> SearchDirectories = [];

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint AddDllDirectory(string newDirectory);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetDefaultDllDirectories(uint directoryFlags);

    private const uint LOAD_LIBRARY_SEARCH_DEFAULT_DIRS = 0x00001000;

    /// <summary>
    /// Registers candidate directories where MaaFramework.dll / MaaAgentClient.dll and their dependencies live.
    /// Must be called before first P/Invoke when running outside the app root (e.g. unit/smoke tests).
    /// </summary>
    public static void RegisterNativeSearchPaths(params string[] directories)
    {
        lock (ResolverLock)
        {
            foreach (var dir in directories)
            {
                if (string.IsNullOrWhiteSpace(dir)) continue;
                var full = Path.GetFullPath(dir);
                if (!Directory.Exists(full)) continue;
                if (!SearchDirectories.Contains(full, StringComparer.OrdinalIgnoreCase))
                {
                    SearchDirectories.Add(full);
                    try
                    {
                        SetDefaultDllDirectories(LOAD_LIBRARY_SEARCH_DEFAULT_DIRS);
                        AddDllDirectory(full);
                    }
                    catch
                    {
                        // Ignore on environments where default DLL directories are already restricted.
                    }
                }
            }

            if (!_resolverInstalled)
            {
                _resolverInstalled = true;
                NativeLibrary.SetDllImportResolver(typeof(MaaNative).Assembly, ResolveNativeLibrary);
            }
        }
    }

    private static nint ResolveNativeLibrary(string libraryName, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!libraryName.StartsWith("Maa", StringComparison.OrdinalIgnoreCase))
            return nint.Zero;

        var fileName = libraryName.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
            ? libraryName
            : libraryName + ".dll";

        List<string> dirs;
        lock (ResolverLock)
            dirs = [.. SearchDirectories];

        // Also check AppContext.BaseDirectory automatically.
        var baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir) && !dirs.Contains(baseDir, StringComparer.OrdinalIgnoreCase))
            dirs.Insert(0, baseDir);

        foreach (var dir in dirs)
        {
            var candidate = Path.Combine(dir, fileName);
            if (File.Exists(candidate) && NativeLibrary.TryLoad(candidate, out var handle))
                return handle;
        }

        return NativeLibrary.TryLoad(libraryName, assembly, searchPath, out var fallback) ? fallback : nint.Zero;
    }

    // ---- Global & Version ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaVersion();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaGlobalSetOption(MaaGlobalOption key, nint value, ulong valSize);

    // ---- StringBuffer ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaStringBufferCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaStringBufferDestroy(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaStringBufferGet(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nuint MaaStringBufferSize(nint handle);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaStringBufferSet(nint handle, string str);

    // ---- ImageBuffer ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaImageBufferCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaImageBufferDestroy(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaImageBufferGetRawData(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaImageBufferWidth(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaImageBufferHeight(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial int MaaImageBufferChannels(nint handle);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaImageBufferIsEmpty(nint handle);

    // ---- Controller ----

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaAdbControllerCreate(
        string adbPath,
        string address,
        ulong screencapMethods,
        ulong inputMethods,
        string configJson,
        string agentPath);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaControllerDestroy(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerSetOption(nint ctrl, MaaCtrlOption key, nint value, ulong valSize);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostConnection(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaControllerPostScreencap(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerCachedImage(nint ctrl, nint imageBuffer);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerConnected(nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaControllerStatus(nint ctrl, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaControllerWait(nint ctrl, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerGetResolution(nint ctrl, out int width, out int height);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaControllerGetUuid(nint ctrl, nint stringBuffer);

    // ---- Resource ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaResourceCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaResourceDestroy(nint res);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaResourcePostBundle(nint res, string path);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceSetOption(nint res, MaaResOption key, nint value, ulong valSize);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaResourceStatus(nint res, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaResourceWait(nint res, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceLoaded(nint res);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaResourceClear(nint res);

    // ---- Tasker ----

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaTaskerCreate();

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaTaskerDestroy(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerBindResource(nint tasker, nint res);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerBindController(nint tasker, nint ctrl);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerInited(nint tasker);

    [LibraryImport(FrameworkDll, StringMarshalling = StringMarshalling.Utf8)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerPostTask(nint tasker, string entry, string pipelineOverrideJson);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaTaskerStatus(nint tasker, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial MaaStatus MaaTaskerWait(nint tasker, long id);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerPostStop(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerRunning(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaTaskerStopping(nint tasker);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial long MaaTaskerAddSink(nint tasker, nint callbackPtr, nint transArg);

    [LibraryImport(FrameworkDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaTaskerRemoveSink(nint tasker, long sinkId);

    // ---- AgentClient ----

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaAgentClientCreateV2(nint identifierStringBuffer);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial nint MaaAgentClientCreateTcp(ushort port);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial void MaaAgentClientDestroy(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientIdentifier(nint client, nint outStringBuffer);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientBindResource(nint client, nint res);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientRegisterResourceSink(nint client, nint res);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientRegisterControllerSink(nint client, nint ctrl);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientRegisterTaskerSink(nint client, nint tasker);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientConnect(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientDisconnect(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientConnected(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientAlive(nint client);

    [LibraryImport(AgentClientDll)]
    [UnmanagedCallConv(CallConvs = [typeof(CallConvCdecl)])]
    public static partial byte MaaAgentClientSetTimeout(nint client, long milliseconds);

    // ---- Helper wrappers ----

    public static string GetVersionString()
    {
        var ptr = MaaVersion();
        return ptr == nint.Zero ? "" : Marshal.PtrToStringUTF8(ptr) ?? "";
    }

    public static bool SetGlobalLogDir(string dir)
    {
        Directory.CreateDirectory(dir);
        var bytes = System.Text.Encoding.UTF8.GetBytes(dir);
        unsafe
        {
            fixed (byte* p = bytes)
            {
                return MaaGlobalSetOption(MaaGlobalOption.LogDir, (nint)p, (ulong)bytes.Length) != 0;
            }
        }
    }

    public static bool SetGlobalBoolOption(MaaGlobalOption option, bool value)
    {
        byte b = value ? (byte)1 : (byte)0;
        unsafe
        {
            return MaaGlobalSetOption(option, (nint)(&b), sizeof(byte)) != 0;
        }
    }

    public static bool SetControllerIntOption(nint ctrl, MaaCtrlOption option, int value)
    {
        unsafe
        {
            return MaaControllerSetOption(ctrl, option, (nint)(&value), sizeof(int)) != 0;
        }
    }

    public static bool SetControllerBoolOption(nint ctrl, MaaCtrlOption option, bool value)
    {
        byte b = value ? (byte)1 : (byte)0;
        unsafe
        {
            return MaaControllerSetOption(ctrl, option, (nint)(&b), sizeof(byte)) != 0;
        }
    }

    public static bool SetResourceIntOption(nint res, MaaResOption option, int value)
    {
        unsafe
        {
            return MaaResourceSetOption(res, option, (nint)(&value), sizeof(int)) != 0;
        }
    }

    public static string ReadStringBuffer(nint stringBuffer)
    {
        var ptr = MaaStringBufferGet(stringBuffer);
        var size = (int)MaaStringBufferSize(stringBuffer);
        if (ptr == nint.Zero || size <= 0)
            return "";
        return Marshal.PtrToStringUTF8(ptr, size) ?? "";
    }
}
