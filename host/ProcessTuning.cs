using System.Diagnostics;
using System.Runtime;
using System.Runtime.InteropServices;

namespace RemoteDesktopHost;

/// <summary>
/// 映像のフレームドロップを減らすためのプロセス設定と、メモリ使用量の記録。
/// </summary>
internal static class ProcessTuning
{
    private const int ProcessPowerThrottling = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;
    private const uint ProcessPowerThrottlingIgnoreTimerResolution = 0x4;

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
    }

    private static readonly object StreamingLock = new();
    private static bool _streaming;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool SetProcessInformation(IntPtr process, int informationClass, ref ProcessPowerThrottlingState information, int size);

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint period);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint period);

    /// <summary>
    /// Windows 11 は、ウィンドウを持たない(バックグラウンドの)プロセスを省電力モード(EcoQoS)にしたり、
    /// タイマー精度を粗くしたりする。これが周期的なフレームドロップの原因になるため、どちらも無効にする。
    /// </summary>
    public static void DisablePowerThrottling()
    {
        try
        {
            var state = new ProcessPowerThrottlingState
            {
                Version = ProcessPowerThrottlingCurrentVersion,
                ControlMask = ProcessPowerThrottlingExecutionSpeed | ProcessPowerThrottlingIgnoreTimerResolution,
                StateMask = 0,
            };
            using var process = Process.GetCurrentProcess();
            if (!SetProcessInformation(process.Handle, ProcessPowerThrottling, ref state, Marshal.SizeOf<ProcessPowerThrottlingState>()))
            {
                Console.WriteLine($"[Tuning] 省電力モードの無効化に失敗: Win32 error {Marshal.GetLastWin32Error()}");
            }
            process.PriorityClass = ProcessPriorityClass.AboveNormal;
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Tuning] プロセス設定に失敗: {ex.Message}");
        }
    }

    /// <summary>配信中だけタイマー精度を 1ms にし、GC による長い停止(世代2のブロッキング GC)を避ける。</summary>
    public static void BeginStreaming()
    {
        lock (StreamingLock)
        {
            if (_streaming) return;
            _streaming = true;
        }
        try { timeBeginPeriod(1); } catch { }
        try { GCSettings.LatencyMode = GCLatencyMode.SustainedLowLatency; } catch { }
    }

    /// <summary>配信が終わったらタイマー精度とGCの設定を戻し、使っていたメモリをできるだけ解放する。</summary>
    public static void EndStreaming()
    {
        lock (StreamingLock)
        {
            if (!_streaming) return;
            _streaming = false;
        }
        try { timeEndPeriod(1); } catch { }
        try { GCSettings.LatencyMode = GCLatencyMode.Interactive; } catch { }
        try
        {
            GCSettings.LargeObjectHeapCompactionMode = GCLargeObjectHeapCompactionMode.CompactOnce;
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(2, GCCollectionMode.Forced, blocking: true, compacting: true);
        }
        catch { }
        CompactHeaps();
        LogMemory("配信終了後");
    }

    [DllImport("kernel32.dll")]
    private static extern int GetProcessHeaps(int count, IntPtr[] heaps);

    [DllImport("kernel32.dll")]
    private static extern UIntPtr HeapCompact(IntPtr heap, uint flags);

    /// <summary>ネイティブのヒープで空いている領域を OS へ返す(使用中のメモリ=PrivateMemory を減らす)。</summary>
    private static void CompactHeaps()
    {
        try
        {
            var heaps = new IntPtr[256];
            var count = Math.Min(GetProcessHeaps(heaps.Length, heaps), heaps.Length);
            for (var i = 0; i < count; i++)
            {
                HeapCompact(heaps[i], 0);
            }
        }
        catch (Exception ex)
        {
            Console.WriteLine($"[Tuning] ヒープの圧縮に失敗: {ex.Message}");
        }
    }

    public static void LogMemory(string label)
    {
        try
        {
            using var process = Process.GetCurrentProcess();
            Console.WriteLine(
                $"[Mem] {label}: private={process.PrivateMemorySize64 / 1024 / 1024}MB, workingSet={process.WorkingSet64 / 1024 / 1024}MB, managed={GC.GetTotalMemory(false) / 1024 / 1024}MB");
        }
        catch { }
    }
}
