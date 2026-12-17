using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Management;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace ClaudeLink {
  public sealed class ChromeSession {
    public readonly string Profile;
    public readonly string Exe;
    public int Pid;
    public bool Vpn = true;
    public int Tunnel, Direct;
    public bool Running { get { return Pid != 0; } }
    public ChromeSession(string profile) {
      Profile = Path.GetFullPath(profile);
      Exe = new[] { "%ProgramW6432%", "%LOCALAPPDATA%", "%ProgramFiles(x86)%" }
        .Select(p => Path.Combine(Environment.ExpandEnvironmentVariables(p), @"Google\Chrome\Application\chrome.exe"))
        .FirstOrDefault(File.Exists);
    }

    public ProcessStartInfo Build(bool vpn, bool restore) {
      if (Exe == null) throw new InvalidOperationException("Google Chrome не найден.");
      var info = vpn ? ProxyLauncher.BuildStartInfo(Exe, RouteManager.Proxy, true)
        : new ProcessStartInfo(Exe) { UseShellExecute = false, Arguments = "--no-proxy-server" };
      info.Arguments += " --user-data-dir=\"" + Profile + "\" --no-first-run --no-default-browser-check --disable-background-mode";
      info.Arguments += restore ? " --restore-last-session" : " --new-window";
      return info;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    static extern IntPtr CommandLineToArgvW(string command, out int count);
    [DllImport("kernel32.dll")] static extern IntPtr LocalFree(IntPtr pointer);

    static string[] Arguments(string command) {
      int count;
      var ptr = CommandLineToArgvW(command, out count);
      if (ptr == IntPtr.Zero) throw new InvalidOperationException("Не удалось определить профиль Chrome.");
      try {
        var args = new string[count];
        for (int i = 0; i < count; i++) args[i] = Marshal.PtrToStringUni(Marshal.ReadIntPtr(ptr, i * IntPtr.Size));
        return args;
      } finally { LocalFree(ptr); }
    }

    public ChromeSession Inspect() {
      var state = new ChromeSession(Profile) { Vpn = Vpn };
      if (Exe == null) return state;
      var owned = new HashSet<int>();
      using (var query = new ManagementObjectSearcher("SELECT ProcessId,CommandLine,ExecutablePath FROM Win32_Process WHERE Name='chrome.exe'"))
      using (var rows = query.Get()) {
        foreach (ManagementObject row in rows) using (row) {
          if (!String.Equals(row["ExecutablePath"] as string, Exe, StringComparison.OrdinalIgnoreCase)) continue;
          string command = row["CommandLine"] as string;
          if (String.IsNullOrEmpty(command)) continue;
          var args = Arguments(command);
          if (!args.Contains("--user-data-dir=" + Profile, StringComparer.OrdinalIgnoreCase)) continue;
          int id = Convert.ToInt32(row["ProcessId"]);
          owned.Add(id);
          if (args.Any(a => a.StartsWith("--type="))) continue;
          if (state.Running) throw new InvalidOperationException("Chrome запускается. Повторите через несколько секунд.");
          state.Pid = id;
          state.Vpn = args.Contains("--proxy-server=" + RouteManager.Proxy);
          if (!state.Vpn && !args.Contains("--no-proxy-server")) throw new InvalidOperationException("Неизвестный режим Chrome. Закройте профиль AI Link.");
        }
      }
      if (state.Running) foreach (var row in TcpTable.Established()) {
        if (!owned.Contains(row.Pid)) continue;
        if (row.RemoteIsLoopback && row.RemotePort == CoreSession.Port) state.Tunnel++;
        else if (!row.RemoteIsLoopback && !row.RemoteIsUnspecified) state.Direct++;
      }
      return state;
    }

    [DllImport("user32.dll")] static extern bool EnumWindows(WindowCallback callback, IntPtr data);
    delegate bool WindowCallback(IntPtr hwnd, IntPtr data);
    [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr hwnd, out int pid);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr hwnd);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr hwnd, uint message, IntPtr w, IntPtr l);
    [DllImport("user32.dll",CharSet=CharSet.Unicode)] static extern int GetClassName(IntPtr hwnd, System.Text.StringBuilder name, int length);

    public void CloseForSwitch() {
      if (!Running) return;
      using (var process = Process.GetProcessById(Pid)) {
        if (Inspect().Pid != Pid || process.HasExited) throw new InvalidOperationException("Состояние Chrome изменилось. Повторите переключение.");
        EnumWindows(delegate(IntPtr hwnd, IntPtr data) {
          int id;
          GetWindowThreadProcessId(hwnd, out id);
          if (id == Pid && IsWindowVisible(hwnd)) {
            var name = new System.Text.StringBuilder(128);
            GetClassName(hwnd, name, name.Capacity);
            if (name.ToString() == "Chrome_WidgetWin_1") PostMessage(hwnd, 0x0010, IntPtr.Zero, IntPtr.Zero);
          }
          return true;
        }, IntPtr.Zero);
        if (!process.WaitForExit(12000)) throw new InvalidOperationException("Chrome остался открыт. Завершите загрузки и закройте окна профиля AI Link.");
      }
    }

    public async Task<ChromeSession> Open(bool vpn, bool restore) {
      using (Process.Start(Build(vpn, restore))) { }
      for (int i = 0; i < 16; i++) {
        await Task.Delay(350);
        var state = await Task.Run(() => Inspect());
        if (state.Running && state.Vpn == vpn) return state;
      }
      throw new InvalidOperationException("Не удалось подтвердить режим Chrome. Проверьте открытые окна AI Link.");
    }
  }
}
