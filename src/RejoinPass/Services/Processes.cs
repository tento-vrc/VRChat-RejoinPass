using System.Diagnostics;
using System.Runtime.InteropServices;

namespace RejoinPass.Services;

/// <summary>Finds running processes by name. Names are cached by process ID and fully re-read once a minute.</summary>
internal static class Processes
{
    private const uint QueryLimitedInformation = 0x1000;
    private static readonly long FullRefreshTicks = Stopwatch.Frequency * 60;

    private static readonly object Gate = new();

    /// <summary>Executable name by process ID ("" when it could not be read).</summary>
    private static Dictionary<uint, string> _names = new();

    private static long _fullRefreshAt;
    private static uint[] _idBuffer = new uint[1024];

    /// <summary>IDs of the running processes with this name (without ".exe").</summary>
    public static HashSet<int> Ids(string name)
    {
        var exeName = name + ".exe";
        var found = new HashSet<int>();

        lock (Gate)
        {
            var ids = EnumerateIds();
            var now = Stopwatch.GetTimestamp();
            var full = now - _fullRefreshAt > FullRefreshTicks;
            if (full) _fullRefreshAt = now;

            var names = new Dictionary<uint, string>(ids.Length);
            foreach (var id in ids)
            {
                if (full || !_names.TryGetValue(id, out var exe)) exe = ReadName(id);
                names[id] = exe;
                if (string.Equals(exe, exeName, StringComparison.OrdinalIgnoreCase)) found.Add((int)id);
            }

            // Keep only running processes
            _names = names;
        }

        return found;
    }

    public static bool IsRunning(string name) => Ids(name).Count > 0;

    private static ReadOnlySpan<uint> EnumerateIds()
    {
        while (true)
        {
            var size = (uint)(_idBuffer.Length * sizeof(uint));
            if (!EnumProcesses(_idBuffer, size, out var needed)) return [];

            // Retry with a larger buffer
            if (needed < size) return _idBuffer.AsSpan(0, (int)(needed / sizeof(uint)));
            _idBuffer = new uint[_idBuffer.Length * 2];
        }
    }

    private static string ReadName(uint id)
    {
        var handle = OpenProcess(QueryLimitedInformation, false, id);
        if (handle == IntPtr.Zero) return "";

        try
        {
            var buffer = new char[1024];
            var length = (uint)buffer.Length;
            return QueryFullProcessImageNameW(handle, 0, buffer, ref length)
                ? Path.GetFileName(new string(buffer, 0, (int)length))
                : "";
        }
        finally
        {
            CloseHandle(handle);
        }
    }

    [DllImport("psapi.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumProcesses([Out] uint[] processIds, uint size, out uint needed);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint access, [MarshalAs(UnmanagedType.Bool)] bool inherit, uint processId);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(IntPtr process, uint flags, [Out] char[] name, ref uint size);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr handle);
}
