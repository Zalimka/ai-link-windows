using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Web.Script.Serialization;

namespace ClaudeLink {
  public sealed class AgentSpec {
    public string Id { get; set; }
    public string Name { get; set; }
    public string Vendor { get; set; }
    public string Mark { get; set; }
    public string Kind { get; set; }
    public string Exe { get; set; }
    public string Match { get; set; }
    public string Accent { get; set; }

    public string ExePath { get { return Environment.ExpandEnvironmentVariables(Exe ?? ""); } }
    public bool Installed { get { return !String.IsNullOrWhiteSpace(Exe) && File.Exists(ExePath); } }

    public string[] Fragments {
      get {
        var list = new List<string>();
        if (!String.IsNullOrWhiteSpace(Match))
          foreach (string part in Match.Split('|'))
            if (!String.IsNullOrWhiteSpace(part)) list.Add(Environment.ExpandEnvironmentVariables(part.Trim()));
        if (list.Count == 0 && !String.IsNullOrWhiteSpace(Exe)) list.Add(Path.GetDirectoryName(ExePath) + "\\");
        return list.ToArray();
      }
    }
  }

  public static class AgentCatalog {
    public static string FileName = "agents.json";

    public static List<AgentSpec> Load(string root) {
      string path = Path.Combine(root, FileName);
      if (!File.Exists(path)) return Defaults();
      List<AgentSpec> list;
      try { list = new JavaScriptSerializer().Deserialize<List<AgentSpec>>(File.ReadAllText(path)); }
      catch (ArgumentException) { throw new InvalidOperationException("Некорректный agents.json: проверь запятые и кавычки."); }
      catch (InvalidOperationException) { throw new InvalidOperationException("Некорректный agents.json: проверь запятые и кавычки."); }
      if (list == null || list.Count == 0) return Defaults();
      var ids = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
      foreach (var spec in list) {
        if (String.IsNullOrWhiteSpace(spec.Id) || String.IsNullOrWhiteSpace(spec.Name) || !ids.Add(spec.Id))
          throw new InvalidOperationException("В agents.json у каждой нейросети нужен уникальный Id и Name.");
        if (String.IsNullOrWhiteSpace(spec.Kind)) spec.Kind = "proxy";
        if (String.IsNullOrWhiteSpace(spec.Mark)) spec.Mark = spec.Name.Substring(0, Math.Min(2, spec.Name.Length)).ToUpperInvariant();
        if (String.IsNullOrWhiteSpace(spec.Accent)) spec.Accent = "#38D3E6";
      }
      return list;
    }

    public static List<AgentSpec> Defaults() {
      return new List<AgentSpec> {
        new AgentSpec { Id = "claude", Name = "Claude", Vendor = "Anthropic · Claude Code", Mark = "CL", Kind = "claude", Accent = "#D4876A",
          Exe = @"%LOCALAPPDATA%\Microsoft\WindowsApps\claude-desktop.exe", Match = @"\WindowsApps\Claude_|\claude-code\" },
        new AgentSpec { Id = "chatgpt", Name = "ChatGPT", Vendor = "OpenAI · Codex", Mark = "GP", Kind = "chatgpt", Accent = "#5BBF9F",
          Exe = @"%LOCALAPPDATA%\Microsoft\WindowsApps\chatgpt-desktop.exe", Match = @"\WindowsApps\OpenAI.Codex_" },
        new AgentSpec { Id = "antigravity", Name = "Antigravity", Vendor = "Google · Gemini", Mark = "AG", Kind = "proxy", Accent = "#7B9CF0",
          Exe = @"%LOCALAPPDATA%\Programs\antigravity\Antigravity.exe" },
        new AgentSpec { Id = "antigravity-ide", Name = "Antigravity IDE", Vendor = "Google · Gemini", Mark = "AI", Kind = "proxy", Accent = "#9DB3F0",
          Exe = @"%LOCALAPPDATA%\Programs\Antigravity IDE\Antigravity IDE.exe" },
        new AgentSpec { Id = "copilot", Name = "GitHub Copilot", Vendor = "GitHub", Mark = "CP", Kind = "proxy", Accent = "#B9C0CA",
          Exe = @"%LOCALAPPDATA%\Programs\GitHub Copilot\github.exe" },
        new AgentSpec { Id = "opencode", Name = "OpenCode", Vendor = "SST · агент", Mark = "OC", Kind = "proxy", Accent = "#D9B45A",
          Exe = @"%LOCALAPPDATA%\Programs\@opencode-aidesktop\OpenCode.exe" },
        new AgentSpec { Id = "craft", Name = "Craft", Vendor = "Craft Agents", Mark = "CR", Kind = "proxy", Accent = "#A98BE8",
          Exe = @"%LOCALAPPDATA%\Programs\@craft-internaldesktop\Craft.exe" },
        new AgentSpec { Id = "zcode", Name = "ZCode", Vendor = "Z.ai · GLM", Mark = "ZC", Kind = "proxy", Accent = "#E07A93",
          Exe = @"%LOCALAPPDATA%\Programs\ZCode\ZCode.exe" }
      };
    }
  }

  public sealed class AgentSample {
    public int Processes;
    public long Memory;
    public DateTime? StartedUtc;
    public int Tunnel;
    public int Direct;
    public readonly SortedSet<string> Endpoints = new SortedSet<string>();
    public readonly List<int> AppPids = new List<int>();
  }

  public sealed class NetworkSample {
    public readonly Dictionary<string, AgentSample> Agents = new Dictionary<string, AgentSample>(StringComparer.OrdinalIgnoreCase);
    public int TunnelConnections;
    public string Server;
    public string LocalAddress;
    public DateTime? EngineStartedUtc;
  }

  public static class AgentMonitor {
    sealed class CachedImage { public string Path; public DateTime? Started; }
    static readonly Dictionary<int, CachedImage> pathCache = new Dictionary<int, CachedImage>();
    static DateTime cacheBorn = DateTime.UtcNow;

    public static NetworkSample Sample(IList<AgentSpec> agents, int[] proxyPorts, int enginePid) {
      var sample = new NetworkSample();
      var owner = new Dictionary<int, AgentSample>();
      var fragments = new List<KeyValuePair<AgentSpec, string[]>>();
      foreach (var spec in agents) {
        sample.Agents[spec.Id] = new AgentSample();
        fragments.Add(new KeyValuePair<AgentSpec, string[]>(spec, spec.Fragments));
      }
      if ((DateTime.UtcNow - cacheBorn).TotalSeconds > 30) { pathCache.Clear(); cacheBorn = DateTime.UtcNow; }
      var alive = new HashSet<int>();
      foreach (var process in Process.GetProcesses()) {
        try {
          if (process.Id <= 4) continue;
          alive.Add(process.Id);
          CachedImage cached;
          if (!pathCache.TryGetValue(process.Id, out cached)) {
            DateTime? born;
            cached = new CachedImage { Path = ImagePath(process.Id, out born), Started = born };
            pathCache[process.Id] = cached;
          }
          string path = cached.Path;
          DateTime? started = cached.Started;
          if (path == null) continue;
          foreach (var pair in fragments) {
            int hit = -1;
            for (int i = 0; i < pair.Value.Length; i++)
              if (path.IndexOf(pair.Value[i], StringComparison.OrdinalIgnoreCase) >= 0) { hit = i; break; }
            if (hit < 0) continue;
            var agent = sample.Agents[pair.Key.Id];
            agent.Processes++;
            try { agent.Memory += process.WorkingSet64; } catch (InvalidOperationException) { }
            if (started.HasValue && (!agent.StartedUtc.HasValue || started.Value < agent.StartedUtc.Value)) agent.StartedUtc = started;
            if (hit == 0 && IsAppImage(pair.Key, path)) agent.AppPids.Add(process.Id);
            owner[process.Id] = agent;
            break;
          }
        } finally { process.Dispose(); }
      }
      var gone = new List<int>();
      foreach (int pid in pathCache.Keys) if (!alive.Contains(pid)) gone.Add(pid);
      foreach (int pid in gone) pathCache.Remove(pid);
      if (enginePid > 0) { DateTime? engineStarted; if (ImagePath(enginePid, out engineStarted) != null) sample.EngineStartedUtc = engineStarted; }
      var ports = new HashSet<int>(proxyPorts);
      foreach (var row in TcpTable.Established()) {
        bool toProxy = row.RemoteIsLoopback && row.RemoteIsV4 && ports.Contains(row.RemotePort);
        if (toProxy && row.Pid != enginePid) sample.TunnelConnections++;
        if (enginePid > 0 && row.Pid == enginePid && !row.RemoteIsLoopback && sample.Server == null) {
          sample.Server = row.RemoteAddress;
          sample.LocalAddress = row.LocalAddress;
        }
        AgentSample agentSample;
        if (!owner.TryGetValue(row.Pid, out agentSample)) continue;
        if (toProxy) agentSample.Tunnel++;
        else if (!row.RemoteIsLoopback && !row.RemoteIsUnspecified) {
          agentSample.Direct++;
          agentSample.Endpoints.Add(row.RemoteAddress + ":" + row.RemotePort);
        }
      }
      return sample;
    }

    internal static bool IsAppImage(AgentSpec spec, string path) {
      return spec.Kind != "chatgpt" || String.Equals(Path.GetFileName(path), "ChatGPT.exe", StringComparison.OrdinalIgnoreCase);
    }

    public static List<int> AppProcesses(AgentSpec spec) {
      var result = new List<int>();
      string[] fragments = spec.Fragments;
      if (fragments.Length == 0) return result;
      foreach (var process in Process.GetProcesses()) {
        try {
          DateTime? started;
          string path = ImagePath(process.Id, out started);
          if (path != null && IsAppImage(spec, path) && path.IndexOf(fragments[0], StringComparison.OrdinalIgnoreCase) >= 0) result.Add(process.Id);
        } finally { process.Dispose(); }
      }
      return result;
    }

    public static bool AnyRunning(string processName, string fragment) {
      bool found = false;
      foreach (var process in Process.GetProcessesByName(processName)) {
        try {
          DateTime? started;
          string path = found ? null : ImagePath(process.Id, out started);
          if (path != null && path.IndexOf(fragment, StringComparison.OrdinalIgnoreCase) >= 0) found = true;
        } finally { process.Dispose(); }
      }
      return found;
    }

    public static string ImagePath(int pid, out DateTime? startedUtc) {
      startedUtc = null;
      IntPtr handle = OpenProcess(0x1000, false, pid);
      if (handle == IntPtr.Zero) return null;
      try {
        var builder = new StringBuilder(1024);
        int size = builder.Capacity;
        if (!QueryFullProcessImageName(handle, 0, builder, ref size)) return null;
        long created, exited, kernel, user;
        if (GetProcessTimes(handle, out created, out exited, out kernel, out user) && created > 0) startedUtc = DateTime.FromFileTimeUtc(created);
        return builder.ToString(0, size);
      } finally { CloseHandle(handle); }
    }

    [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern bool QueryFullProcessImageName(IntPtr process, int flags, StringBuilder name, ref int size);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool GetProcessTimes(IntPtr process, out long creation, out long exit, out long kernel, out long user);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr handle);
  }

  public struct TcpConnection {
    public int Pid;
    public string LocalAddress;
    public int LocalPort;
    public string RemoteAddress;
    public int RemotePort;
    public bool RemoteIsLoopback;
    public bool RemoteIsUnspecified;
    public bool RemoteIsV4;
  }

  public static class TcpTable {
    const int StateListen = 2;
    const int StateEstablished = 5;

    public static List<TcpConnection> Established() {
      var list = new List<TcpConnection>();
      Read(2, 24, list, StateEstablished);
      Read(23, 56, list, StateEstablished);
      return list;
    }

    public static int ListenerPid(int port) {
      var list = new List<TcpConnection>();
      Read(2, 24, list, StateListen);
      foreach (var row in list) if (row.LocalPort == port && row.LocalAddress == "127.0.0.1") return row.Pid;
      return 0;
    }

    static void Read(int family, int rowSize, List<TcpConnection> list, int state) {
      int size = 0;
      uint status = GetExtendedTcpTable(IntPtr.Zero, ref size, false, family, 5, 0);
      if (status != 122 && status != 0) return;
      IntPtr buffer = Marshal.AllocHGlobal(size);
      try {
        if (GetExtendedTcpTable(buffer, ref size, false, family, 5, 0) != 0) return;
        int count = Marshal.ReadInt32(buffer);
        var row = new byte[rowSize];
        for (int i = 0; i < count; i++) {
          Marshal.Copy(IntPtr.Add(buffer, 4 + i * rowSize), row, 0, rowSize);
          if (family == 2) {
            if (BitConverter.ToInt32(row, 0) != state) continue;
            var remote = new IPAddress(new[] { row[12], row[13], row[14], row[15] });
            list.Add(new TcpConnection {
              Pid = BitConverter.ToInt32(row, 20),
              LocalAddress = new IPAddress(new[] { row[4], row[5], row[6], row[7] }).ToString(),
              LocalPort = (row[8] << 8) | row[9],
              RemoteAddress = remote.ToString(),
              RemotePort = (row[16] << 8) | row[17],
              RemoteIsLoopback = IPAddress.IsLoopback(remote),
              RemoteIsUnspecified = remote.Equals(IPAddress.Any),
              RemoteIsV4 = true
            });
          } else {
            if (BitConverter.ToInt32(row, 48) != state) continue;
            var localBytes = new byte[16]; Array.Copy(row, 0, localBytes, 0, 16);
            var remoteBytes = new byte[16]; Array.Copy(row, 24, remoteBytes, 0, 16);
            var remote = new IPAddress(remoteBytes);
            bool mappedV4 = remote.IsIPv4MappedToIPv6;
            var effective = mappedV4 ? remote.MapToIPv4() : remote;
            list.Add(new TcpConnection {
              Pid = BitConverter.ToInt32(row, 52),
              LocalAddress = new IPAddress(localBytes).ToString(),
              LocalPort = (row[20] << 8) | row[21],
              RemoteAddress = effective.ToString(),
              RemotePort = (row[44] << 8) | row[45],
              RemoteIsLoopback = IPAddress.IsLoopback(effective),
              RemoteIsUnspecified = effective.Equals(IPAddress.IPv6Any) || effective.Equals(IPAddress.Any),
              RemoteIsV4 = mappedV4
            });
          }
        }
      } finally { Marshal.FreeHGlobal(buffer); }
    }

    [DllImport("iphlpapi.dll", SetLastError = true)] static extern uint GetExtendedTcpTable(IntPtr table, ref int size, bool order, int family, int tableClass, uint reserved);
  }

  public sealed class ClaudeSessionInfo {
    public int Live;
    public int Busy;
    public readonly List<string> Names = new List<string>();
  }

  public sealed class ClaudeUsage {
    readonly string projects;
    readonly Dictionary<string, long> offsets = new Dictionary<string, long>(StringComparer.OrdinalIgnoreCase);
    readonly Dictionary<string, long> messages = new Dictionary<string, long>(StringComparer.Ordinal);
    DateTime day = DateTime.Today;
    public long OutputTokens { get; private set; }
    public int Replies { get { return messages.Count; } }
    public string Model { get; private set; }
    public DateTime? LastReplyUtc { get; private set; }

    public ClaudeUsage(string home) { projects = Path.Combine(home, ".claude", "projects"); }

    public static ClaudeSessionInfo Sessions(string home) {
      var info = new ClaudeSessionInfo();
      string directory = Path.Combine(home, ".claude", "sessions");
      if (!Directory.Exists(directory)) return info;
      var serializer = new JavaScriptSerializer();
      foreach (string file in Directory.GetFiles(directory, "*.json")) {
        try {
          var values = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(file, Encoding.UTF8));
          object pidValue;
          if (values == null || !values.TryGetValue("pid", out pidValue)) continue;
          int pid = Convert.ToInt32(pidValue, CultureInfo.InvariantCulture);
          DateTime? started;
          string path = AgentMonitor.ImagePath(pid, out started);
          if (path == null || path.IndexOf("claude", StringComparison.OrdinalIgnoreCase) < 0) continue;
          info.Live++;
          object status, name;
          if (values.TryGetValue("status", out status) && String.Equals(status as string, "busy", StringComparison.Ordinal)) info.Busy++;
          if (values.TryGetValue("name", out name) && name is string && info.Names.Count < 3) info.Names.Add((string)name);
        } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (FormatException) { }
        catch (OverflowException) { }
      }
      return info;
    }

    public void Scan() {
      if (day != DateTime.Today) {
        day = DateTime.Today;
        offsets.Clear(); messages.Clear(); OutputTokens = 0; LastReplyUtc = null;
      }
      if (!Directory.Exists(projects)) return;
      DateTime since = day;
      foreach (string file in Directory.EnumerateFiles(projects, "*.jsonl", SearchOption.AllDirectories)) {
        try {
          var info = new FileInfo(file);
          if (info.LastWriteTime < since) continue;
          long offset;
          offsets.TryGetValue(file, out offset);
          if (info.Length < offset) offset = 0;
          if (info.Length == offset) continue;
          offsets[file] = ReadFrom(file, offset);
        } catch (IOException) { }
        catch (UnauthorizedAccessException) { }
      }
    }

    long ReadFrom(string file, long offset) {
      using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete, 1 << 16)) {
        stream.Seek(offset, SeekOrigin.Begin);
        var line = new MemoryStream();
        bool skipping = false;
        var buffer = new byte[1 << 20];
        long position = offset, committed = offset;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0) {
          int start = 0;
          for (int i = 0; i < read; i++) {
            if (buffer[i] != (byte)'\n') continue;
            if (!skipping) { line.Write(buffer, start, i - start); Consume(line.GetBuffer(), (int)line.Length); }
            line.SetLength(0); skipping = false;
            start = i + 1;
            committed = position + i + 1;
          }
          if (!skipping && start < read) {
            line.Write(buffer, start, read - start);
            if (line.Length > 8 * 1024 * 1024) { line.SetLength(0); skipping = true; }
          }
          position += read;
        }
        return committed;
      }
    }

    static readonly byte[] AssistantMarker = Encoding.ASCII.GetBytes("\"type\":\"assistant\"");
    static readonly byte[] OutputMarker = Encoding.ASCII.GetBytes("\"output_tokens\":");

    void Consume(byte[] bytes, int length) {
      if (length < 64 || IndexOf(bytes, length, AssistantMarker) < 0 || IndexOf(bytes, length, OutputMarker) < 0) return;
      string text = Encoding.UTF8.GetString(bytes, 0, length);
      string stamp = Field(text, "\"timestamp\":\"");
      DateTime when;
      if (stamp == null || !DateTime.TryParse(stamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out when)) return;
      if (when.ToLocalTime().Date != day) return;
      int usage = text.IndexOf("\"usage\":{", StringComparison.Ordinal);
      if (usage < 0) return;
      long tokens = Number(text, text.IndexOf("\"output_tokens\":", usage, StringComparison.Ordinal) + 16);
      string id = Field(text, "\"id\":\"msg_");
      if (id == null) return;
      string model = Field(text, "\"model\":\"");
      long previous;
      if (messages.TryGetValue(id, out previous)) {
        if (tokens > previous) { OutputTokens += tokens - previous; messages[id] = tokens; }
      } else { messages[id] = tokens; OutputTokens += tokens; }
      var utc = when.ToUniversalTime();
      if (!LastReplyUtc.HasValue || utc >= LastReplyUtc.Value) {
        LastReplyUtc = utc;
        if (!String.IsNullOrEmpty(model) && model[0] != '<') Model = model;
      }
    }

    static string Field(string text, string marker) {
      int start = text.IndexOf(marker, StringComparison.Ordinal);
      if (start < 0) return null;
      start += marker.Length;
      int end = text.IndexOf('"', start);
      return end > start && end - start < 200 ? text.Substring(start, end - start) : null;
    }

    static long Number(string text, int start) {
      if (start < 16) return 0;
      long value = 0;
      for (int i = start; i < text.Length && i < start + 12; i++) {
        char c = text[i];
        if (c < '0' || c > '9') break;
        value = value * 10 + (c - '0');
      }
      return value;
    }

    static int IndexOf(byte[] data, int length, byte[] pattern) {
      int last = length - pattern.Length;
      byte first = pattern[0];
      for (int i = 0; i <= last; i++) {
        if (data[i] != first) continue;
        int j = 1;
        while (j < pattern.Length && data[i + j] == pattern[j]) j++;
        if (j == pattern.Length) return i;
      }
      return -1;
    }
  }

  public sealed class CodexLimits {
    public bool Found;
    public double PrimaryPercent;
    public int PrimaryWindowMinutes;
    public DateTime? PrimaryResetUtc;
    public double SecondaryPercent;
    public DateTime? SecondaryResetUtc;
    public string Plan;
    public string Model;
    public DateTime? LastActivity;

    public static CodexLimits Read(string home) {
      var limits = new CodexLimits();
      string codex = Path.Combine(home, ".codex");
      try {
        string config = Path.Combine(codex, "config.toml");
        if (File.Exists(config)) {
          var match = Regex.Match(File.ReadAllText(config), "^model\\s*=\\s*\"([^\"]{1,80})\"", RegexOptions.Multiline);
          if (match.Success) limits.Model = match.Groups[1].Value;
        }
      } catch (IOException) { }
      catch (UnauthorizedAccessException) { }
      string sessions = Path.Combine(codex, "sessions");
      if (!Directory.Exists(sessions)) return limits;
      var files = new List<FileInfo>();
      for (int back = 0; back < 10 && files.Count < 6; back++) {
        DateTime date = DateTime.Today.AddDays(-back);
        string directory = Path.Combine(sessions, date.ToString("yyyy"), date.ToString("MM"), date.ToString("dd"));
        if (!Directory.Exists(directory)) continue;
        foreach (string file in Directory.GetFiles(directory, "rollout-*.jsonl")) files.Add(new FileInfo(file));
      }
      files.Sort(delegate(FileInfo a, FileInfo b) { return b.LastWriteTimeUtc.CompareTo(a.LastWriteTimeUtc); });
      if (files.Count > 0) limits.LastActivity = files[0].LastWriteTime;
      for (int i = 0; i < files.Count && i < 3; i++) {
        try { if (limits.Parse(Tail(files[i].FullName, 2 * 1024 * 1024))) return limits; }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
      }
      return limits;
    }

    static string Tail(string file, int bytes) {
      using (var stream = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
        int count = (int)Math.Min(bytes, stream.Length);
        stream.Seek(-count, SeekOrigin.End);
        var buffer = new byte[count];
        int total = 0, read;
        while (total < count && (read = stream.Read(buffer, total, count - total)) > 0) total += read;
        return Encoding.UTF8.GetString(buffer, 0, total);
      }
    }

    bool Parse(string text) {
      int marker = text.LastIndexOf("\"rate_limits\":{", StringComparison.Ordinal);
      if (marker < 0) return false;
      int start = text.IndexOf('{', marker);
      int depth = 0, end = -1;
      bool quoted = false;
      for (int i = start; i < text.Length; i++) {
        char c = text[i];
        if (quoted) { if (c == '\\') i++; else if (c == '"') quoted = false; continue; }
        if (c == '"') quoted = true;
        else if (c == '{') depth++;
        else if (c == '}' && --depth == 0) { end = i; break; }
      }
      if (end < 0) return false;
      Dictionary<string, object> values;
      try { values = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(text.Substring(start, end - start + 1)); }
      catch (ArgumentException) { return false; }
      catch (InvalidOperationException) { return false; }
      if (values == null) return false;
      object value;
      if (values.TryGetValue("plan_type", out value) && value is string) Plan = (string)value;
      DateTime? reset; int window;
      PrimaryPercent = Window(values, "primary", out reset, out window); PrimaryResetUtc = reset; PrimaryWindowMinutes = window;
      SecondaryPercent = Window(values, "secondary", out reset, out window); SecondaryResetUtc = reset;
      Found = true;
      return true;
    }

    static double Window(Dictionary<string, object> values, string key, out DateTime? resetUtc, out int windowMinutes) {
      resetUtc = null; windowMinutes = 0;
      object value;
      if (!values.TryGetValue(key, out value)) return 0;
      var window = value as Dictionary<string, object>;
      if (window == null) return 0;
      object used, resets, minutes;
      double percent = window.TryGetValue("used_percent", out used) && used != null ? Convert.ToDouble(used, CultureInfo.InvariantCulture) : 0;
      if (window.TryGetValue("window_minutes", out minutes) && minutes != null) windowMinutes = Convert.ToInt32(minutes, CultureInfo.InvariantCulture);
      if (window.TryGetValue("resets_at", out resets) && resets != null)
        resetUtc = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Convert.ToDouble(resets, CultureInfo.InvariantCulture));
      if (resetUtc.HasValue && resetUtc.Value <= DateTime.UtcNow) { percent = 0; resetUtc = null; }
      return Math.Max(0, Math.Min(100, percent));
    }
  }
}
