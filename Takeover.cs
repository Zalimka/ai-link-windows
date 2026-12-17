using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;

namespace ClaudeLink {
  public sealed class Handover : IDisposable {
    public int EnginePid { get; private set; }
    public int PanelPid { get; private set; }
    IntPtr job;

    Handover(int enginePid, int panelPid, IntPtr job) { EnginePid = enginePid; PanelPid = panelPid; this.job = job; }

    public static Handover Prepare(string root) {
      string engine = Path.GetFullPath(Path.Combine(root, "engine", "xray.exe"));
      int pid = TcpTable.ListenerPid(CoreSession.Port);
      if (pid == 0) throw new InvalidOperationException("Туннель сейчас не запущен — передавать нечего.");
      if (TcpTable.ListenerPid(17892) != pid) throw new InvalidOperationException("Порт 17892 держит другой процесс. Передача отменена, туннель не тронут.");
      DateTime? started;
      string path = AgentMonitor.ImagePath(pid, out started);
      if (path == null || !String.Equals(Path.GetFullPath(path), engine, StringComparison.OrdinalIgnoreCase))
        throw new InvalidOperationException("Порт 17891 держит не встроенный движок AI Link. Передача отменена.");
      var candidates = new List<int>();
      int parent = ParentPid(pid);
      if (parent > 0) candidates.Add(parent);
      int self = Process.GetCurrentProcess().Id;
      foreach (var process in Process.GetProcesses()) {
        using (process)
          if (process.Id != self && !candidates.Contains(process.Id) && process.ProcessName.StartsWith("AI Link", StringComparison.OrdinalIgnoreCase)) candidates.Add(process.Id);
      }
      foreach (int candidate in candidates) {
        string name;
        try { using (var panel = Process.GetProcessById(candidate)) name = panel.ProcessName; }
        catch (ArgumentException) { continue; }
        if (candidate == self || !name.StartsWith("AI Link", StringComparison.OrdinalIgnoreCase)) continue;
        IntPtr found;
        try { found = FindJob(candidate, pid); }
        catch (Win32Exception) { continue; }
        if (found != IntPtr.Zero) return new Handover(pid, candidate, found);
      }
      throw new InvalidOperationException("Не найдена панель AI Link, которая управляет движком. Туннель не тронут.");
    }

    public void ReleaseOldPanel() {
      using (var old = Process.GetProcessById(PanelPid)) {
        old.Kill();
        if (!old.WaitForExit(5000)) throw new TimeoutException("Старая панель не завершилась за 5 секунд.");
      }
      using (var engine = Process.GetProcessById(EnginePid))
        if (engine.HasExited) throw new InvalidOperationException("Движок остановился вместе со старой панелью.");
    }

    public IntPtr TakeJob() {
      IntPtr value = job;
      job = IntPtr.Zero;
      return value;
    }

    public void Dispose() {
      if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
    }

    static IntPtr FindJob(int owner, int enginePid) {
      IntPtr source = OpenProcess(0x0040, false, owner);
      if (source == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error(), "Нет доступа к старой панели.");
      IntPtr engine = OpenProcess(0x1000, false, enginePid);
      if (engine == IntPtr.Zero) { CloseHandle(source); throw new Win32Exception(Marshal.GetLastWin32Error(), "Нет доступа к движку."); }
      try {
        IntPtr self = GetCurrentProcess();
        for (long value = 4; value < 0x40000; value += 4) {
          IntPtr copy;
          if (!DuplicateHandle(source, new IntPtr(value), self, out copy, 0, false, 2)) continue;
          bool member;
          if (IsProcessInJob(engine, copy, out member) && member && KillsOnClose(copy)) return copy;
          CloseHandle(copy);
        }
        return IntPtr.Zero;
      } finally { CloseHandle(engine); CloseHandle(source); }
    }

    static bool KillsOnClose(IntPtr handle) {
      int size = Marshal.SizeOf(typeof(ExtendedLimits));
      IntPtr buffer = Marshal.AllocHGlobal(size);
      try {
        int returned;
        if (!QueryInformationJobObject(handle, 9, buffer, size, out returned)) return false;
        var limits = (ExtendedLimits)Marshal.PtrToStructure(buffer, typeof(ExtendedLimits));
        return (limits.LimitFlags & 0x2000) != 0;
      } finally { Marshal.FreeHGlobal(buffer); }
    }

    static int ParentPid(int pid) {
      IntPtr handle = OpenProcess(0x1000, false, pid);
      if (handle == IntPtr.Zero) return 0;
      try {
        var info = new BasicInformation();
        int returned;
        return NtQueryInformationProcess(handle, 0, ref info, Marshal.SizeOf(typeof(BasicInformation)), out returned) == 0 ? info.ParentProcessId.ToInt32() : 0;
      } finally { CloseHandle(handle); }
    }

    [StructLayout(LayoutKind.Sequential)] struct BasicInformation {
      public IntPtr ExitStatus, PebBaseAddress, AffinityMask, BasePriority, UniqueProcessId, ParentProcessId;
    }
    [StructLayout(LayoutKind.Sequential)] struct ExtendedLimits {
      public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
      public uint LimitFlags;
      public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
      public uint ActiveProcessLimit;
      public UIntPtr Affinity;
      public uint PriorityClass, SchedulingClass;
      public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
      public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] static extern IntPtr GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool DuplicateHandle(IntPtr sourceProcess, IntPtr sourceHandle, IntPtr targetProcess, out IntPtr targetHandle, uint access, bool inherit, uint options);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool IsProcessInJob(IntPtr process, IntPtr job, out bool result);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool QueryInformationJobObject(IntPtr job, int infoClass, IntPtr info, int length, out int returned);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
    [DllImport("ntdll.dll")] static extern int NtQueryInformationProcess(IntPtr process, int infoClass, ref BasicInformation info, int length, out int returned);
  }
}
