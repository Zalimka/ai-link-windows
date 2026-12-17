using System;
using System.Collections;
using System.Collections.Generic;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace ClaudeLink {
  public sealed class CoreSession : IDisposable {
    public const int Port = 17891;
    readonly string root;
    readonly int port;
    readonly int[] ports;
    readonly SemaphoreSlim gate = new SemaphoreSlim(1, 1);
    Process process;
    IntPtr job;
    bool disposed;
    public DateTime? LastExitTimeUtc { get; private set; }
    public int? LastExitCode { get; private set; }

    public CoreSession(string directory, int port = Port, int[] additionalPorts = null) {
      if (String.IsNullOrWhiteSpace(directory)) throw new ArgumentException("Не указан каталог подключения.");
      ports = ValidatePorts(port, additionalPorts);
      root = Path.GetFullPath(directory);
      this.port = port;
    }

    public bool Running {
      get {
        try { return !disposed && process != null && !process.HasExited && OwnsListeners(process.Id); }
        catch (InvalidOperationException) { return false; }
        catch (Win32Exception) { return false; }
      }
    }

    public int ProcessId {
      get {
        try { return !disposed && process != null && !process.HasExited ? process.Id : 0; }
        catch (InvalidOperationException) { return 0; }
        catch (Win32Exception) { return 0; }
      }
    }

    public static string BuildConfig(string outboundJson, string interfaceName = null, int localPort = Port, int[] additionalPorts = null) {
      int[] configuredPorts = ValidatePorts(localPort, additionalPorts);
      if (String.IsNullOrWhiteSpace(outboundJson) || outboundJson.Length > 262144)
        throw new InvalidOperationException("Не удалось прочитать сохранённый профиль подключения.");
      var serializer = new JavaScriptSerializer { MaxJsonLength = 262144 };
      Dictionary<string, object> outbound;
      try { outbound = serializer.Deserialize<Dictionary<string, object>>(outboundJson); }
      catch (ArgumentException) { throw new InvalidOperationException("Некорректный формат профиля подключения."); }
      object protocol, settingsObject, serversObject;
      if (outbound == null || !outbound.TryGetValue("protocol", out protocol) || (protocol as string != "vless" && protocol as string != "http" && protocol as string != "socks")
          || !outbound.TryGetValue("settings", out settingsObject))
        throw new InvalidOperationException("Нужен профиль VLESS или локальный прокси.");
      var settings = settingsObject as Dictionary<string, object>;
      if (settings == null || !settings.TryGetValue((string)protocol == "vless" ? "vnext" : "servers", out serversObject))
        throw new InvalidOperationException("В профиле не указан сервер подключения.");
      var servers = serversObject as IList;
      if (servers == null || servers.Count != 1 || !(servers[0] is Dictionary<string, object>))
        throw new InvalidOperationException("Профиль должен содержать один выбранный сервер.");
      if ((string)protocol != "vless") {
        var local = (Dictionary<string, object>)servers[0];
        object host, raw;
        if (!local.TryGetValue("address", out host) || !Equals(host, "127.0.0.1") ||
            !local.TryGetValue("port", out raw) || !(raw is int) || (int)raw < 1 || (int)raw > 65535 ||
            Array.IndexOf(configuredPorts, (int)raw) >= 0)
          throw new InvalidOperationException("Нужен локальный прокси на отдельном порту.");
      }
      if (outbound.ContainsKey("proxySettings"))
        throw new InvalidOperationException("Сохранённый профиль зависит от другого прокси.");
      outbound["tag"] = "proxy";
      if (!String.IsNullOrEmpty(interfaceName)) {
        object streamObject, sockoptObject;
        var stream = outbound.TryGetValue("streamSettings", out streamObject) ? streamObject as Dictionary<string, object> : null;
        if (stream == null) stream = new Dictionary<string, object>();
        var sockopt = stream.TryGetValue("sockopt", out sockoptObject) ? sockoptObject as Dictionary<string, object> : null;
        if (sockopt == null) sockopt = new Dictionary<string, object>();
        sockopt["interface"] = interfaceName;
        stream["sockopt"] = sockopt;
        outbound["streamSettings"] = stream;
      }
      var inbounds = new List<object>();
      foreach (int inboundPort in configuredPorts) {
        inbounds.Add(new Dictionary<string, object> {
          { "listen", "127.0.0.1" }, { "port", inboundPort }, { "protocol", "http" }, { "tag", "claude-local-" + inboundPort },
          { "settings", new Dictionary<string, object> { { "allowTransparent", false } } }
        });
      }
      var config = new Dictionary<string, object> {
        { "log", new Dictionary<string, object> { { "loglevel", "error" } } },
        { "inbounds", inbounds },
        { "outbounds", new object[] { outbound } }
      };
      return serializer.Serialize(config);
    }

    public async Task Start() {
      await gate.WaitAsync().ConfigureAwait(false);
      try {
        if (disposed) throw new ObjectDisposedException("CoreSession");
        string interfaceName = ReadInterface();
        if (Running) return;
        StopOwnedProcess();
        foreach (int inboundPort in ports) await EnsurePortAvailable(inboundPort).ConfigureAwait(false);
        string core = Path.Combine(root, "engine", "xray.exe");
        string profile = Path.Combine(root, "connection.dat");
        if (!File.Exists(core)) throw new FileNotFoundException("Не найден встроенный движок подключения.");
        if (!File.Exists(profile)) throw new FileNotFoundException("Не найден сохранённый профиль подключения.");
        byte[] plaintext = null;
        string config;
        try {
          plaintext = ProtectedData.Unprotect(File.ReadAllBytes(profile), null, DataProtectionScope.CurrentUser);
          var extraPorts = new int[ports.Length - 1];
          Array.Copy(ports, 1, extraPorts, 0, extraPorts.Length);
          config = BuildConfig(Encoding.UTF8.GetString(plaintext), interfaceName, port, extraPorts);
        } catch (CryptographicException) {
          throw new InvalidOperationException("Профиль зашифрован для другого пользователя Windows или повреждён. Нужно повторно импортировать подключение.");
        } finally { if (plaintext != null) Array.Clear(plaintext, 0, plaintext.Length); }

        job = CreateKillOnCloseJob();
        process = new Process {
          StartInfo = new ProcessStartInfo(core, "run -config stdin: -format json") {
            WorkingDirectory = Path.GetDirectoryName(core),
            UseShellExecute = false, CreateNoWindow = true, WindowStyle = ProcessWindowStyle.Hidden,
            RedirectStandardInput = true, RedirectStandardOutput = true, RedirectStandardError = true
          },
          EnableRaisingEvents = true
        };
        process.OutputDataReceived += delegate { };
        process.ErrorDataReceived += delegate { };
        if (!process.Start()) throw new InvalidOperationException("Не удалось запустить движок подключения.");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        if (!AssignProcessToJobObject(job, process.Handle))
          throw new Win32Exception(Marshal.GetLastWin32Error(), "Не удалось настроить завершение собственного движка.");
        await process.StandardInput.WriteAsync(config).ConfigureAwait(false);
        process.StandardInput.Close();
        config = null;
        var deadline = Stopwatch.StartNew();
        while (deadline.ElapsedMilliseconds < 5000) {
          if (process.HasExited)
            throw new InvalidOperationException("Движок подключения завершился при запуске. Код: " + process.ExitCode + ".");
          if (OwnsListeners(process.Id)) return;
          await Task.Delay(75).ConfigureAwait(false);
        }
        throw new TimeoutException("Движок не открыл локальный прокси за 5 секунд.");
      } catch {
        StopOwnedProcess();
        throw;
      } finally { gate.Release(); }
    }

    public void Adopt(int pid, IntPtr jobHandle) {
      gate.Wait();
      try {
        if (disposed) throw new ObjectDisposedException("CoreSession");
        StopOwnedProcess();
        job = jobHandle;
        process = Process.GetProcessById(pid);
        if (!OwnsListeners(pid)) throw new InvalidOperationException("Перехваченный движок не держит порты туннеля.");
      } finally { gate.Release(); }
    }

    string ReadInterface() {
      string path = Path.Combine(root, "transport.json");
      if (!File.Exists(path)) return null;
      Dictionary<string, object> transport;
      try { transport = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(path)); }
      catch (ArgumentException) { throw new InvalidOperationException("Некорректный файл настройки сетевого интерфейса."); }
      object value;
      if (transport == null || !transport.TryGetValue("interface", out value) || !(value is string) || String.IsNullOrWhiteSpace((string)value))
        throw new InvalidOperationException("В transport.json нужно указать имя сетевого интерфейса.");
      string name = (string)value;
      foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces()) {
        if (!String.Equals(adapter.Name, name, StringComparison.Ordinal)) continue;
        if (adapter.OperationalStatus != OperationalStatus.Up)
          throw new InvalidOperationException("Сетевой интерфейс «" + name + "» выключен. Другой интерфейс автоматически не выбирается.");
        return name;
      }
      throw new InvalidOperationException("Сетевой интерфейс «" + name + "» не найден. Другой интерфейс автоматически не выбирается.");
    }

    public void Stop() {
      gate.Wait();
      try { StopOwnedProcess(); }
      finally { gate.Release(); }
    }

    public void Dispose() {
      gate.Wait();
      try {
        if (disposed) return;
        disposed = true;
        StopOwnedProcess();
      } finally { gate.Release(); }
    }

    void StopOwnedProcess() {
      if (job != IntPtr.Zero) { CloseHandle(job); job = IntPtr.Zero; }
      if (process == null) return;
      try {
        if (!process.HasExited && !process.WaitForExit(750)) {
          process.Kill();
          process.WaitForExit(1500);
        }
        if (process.HasExited) { LastExitCode = process.ExitCode; LastExitTimeUtc = DateTime.UtcNow; }
      } catch (InvalidOperationException) { }
      catch (Win32Exception) { }
      finally { process.Dispose(); process = null; }
    }

    static int[] ValidatePorts(int mainPort, int[] additionalPorts) {
      var values = new List<int> { mainPort };
      if (additionalPorts != null) values.AddRange(additionalPorts);
      var unique = new HashSet<int>();
      foreach (int value in values) {
        if (value < 1 || value > 65535) throw new ArgumentOutOfRangeException("port", "Локальный порт должен быть от 1 до 65535.");
        if (!unique.Add(value)) throw new ArgumentException("Локальные порты подключения не должны повторяться.", "additionalPorts");
      }
      return values.ToArray();
    }

    static async Task EnsurePortAvailable(int port) {
      var waiting = Stopwatch.StartNew();
      for (;;) {
        var listener = new TcpListener(IPAddress.Loopback, port);
        try { listener.Start(); return; }
        catch (SocketException) {
          if (waiting.ElapsedMilliseconds >= 500)
            throw new InvalidOperationException("Локальный порт " + port + " занят другой программой. Чужое подключение не будет использовано.");
        } finally { listener.Stop(); }
        await Task.Delay(50).ConfigureAwait(false);
      }
    }

    bool OwnsListeners(int pid) {
      foreach (int inboundPort in ports) if (!OwnsListener(pid, inboundPort)) return false;
      return true;
    }

    static bool OwnsListener(int pid, int port) {
      int size = 0;
      uint status = GetExtendedTcpTable(IntPtr.Zero, ref size, false, 2, 3, 0);
      if (status != 122 && status != 0) throw new Win32Exception((int)status);
      IntPtr buffer = Marshal.AllocHGlobal(size);
      try {
        status = GetExtendedTcpTable(buffer, ref size, false, 2, 3, 0);
        if (status != 0) throw new Win32Exception((int)status);
        int count = Marshal.ReadInt32(buffer);
        int rowSize = Marshal.SizeOf(typeof(TcpRow));
        for (int i = 0; i < count; i++) {
          var row = (TcpRow)Marshal.PtrToStructure(IntPtr.Add(buffer, 4 + i * rowSize), typeof(TcpRow));
          int rowPort = (int)(((row.LocalPort & 255) << 8) | ((row.LocalPort >> 8) & 255));
          if (rowPort == port && row.ProcessId == pid && row.LocalAddress == 0x0100007f) return true;
        }
        return false;
      } finally { Marshal.FreeHGlobal(buffer); }
    }

    static IntPtr CreateKillOnCloseJob() {
      IntPtr handle = CreateJobObject(IntPtr.Zero, null);
      if (handle == IntPtr.Zero) throw new Win32Exception(Marshal.GetLastWin32Error());
      var limits = new JobExtendedLimits();
      limits.BasicLimitInformation.LimitFlags = 0x2000;
      int size = Marshal.SizeOf(typeof(JobExtendedLimits));
      IntPtr pointer = Marshal.AllocHGlobal(size);
      try {
        Marshal.StructureToPtr(limits, pointer, false);
        if (!SetInformationJobObject(handle, 9, pointer, (uint)size)) {
          int code = Marshal.GetLastWin32Error();
          CloseHandle(handle);
          throw new Win32Exception(code);
        }
        return handle;
      } finally { Marshal.FreeHGlobal(pointer); }
    }

    [StructLayout(LayoutKind.Sequential)] struct TcpRow {
      public uint State, LocalAddress, LocalPort, RemoteAddress, RemotePort, ProcessId;
    }
    [StructLayout(LayoutKind.Sequential)] struct JobBasicLimits {
      public long PerProcessUserTimeLimit, PerJobUserTimeLimit;
      public uint LimitFlags;
      public UIntPtr MinimumWorkingSetSize, MaximumWorkingSetSize;
      public uint ActiveProcessLimit;
      public UIntPtr Affinity;
      public uint PriorityClass, SchedulingClass;
    }
    [StructLayout(LayoutKind.Sequential)] struct IoCounters {
      public ulong ReadOperationCount, WriteOperationCount, OtherOperationCount, ReadTransferCount, WriteTransferCount, OtherTransferCount;
    }
    [StructLayout(LayoutKind.Sequential)] struct JobExtendedLimits {
      public JobBasicLimits BasicLimitInformation;
      public IoCounters IoInfo;
      public UIntPtr ProcessMemoryLimit, JobMemoryLimit, PeakProcessMemoryUsed, PeakJobMemoryUsed;
    }
    [DllImport("iphlpapi.dll", SetLastError = true)] static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateJobObject(IntPtr attributes, string name);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool SetInformationJobObject(IntPtr job, int infoClass, IntPtr information, uint length);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool AssignProcessToJobObject(IntPtr job, IntPtr process);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
  }
}
