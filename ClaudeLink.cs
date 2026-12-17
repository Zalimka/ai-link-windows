using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using System.Windows.Shell;
using System.Windows.Threading;
using Microsoft.Win32;

namespace ClaudeLink {
  public sealed class Snapshot {
    public bool UrlPresent;
    public string Url;
    public bool PacPresent;
    public string Pac;
    public bool Enabled;
    public string ConfigId;
    public bool PreviousAppliedPresent;
    public string PreviousApplied;
    public bool CreatedProfile;
    public string ExpectedIp;
  }

  public sealed class ProbeResult {
    public bool Success;
    public string Ip;
    public string Error;
    public string ErrorCode;
    public long ElapsedMs;
  }

  public static class ConnectionLog {
    static readonly object Gate = new object();
    public static string Path { get { return System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "logs", "connection.log"); } }
    public static void Write(string phase, string outcome) {
      try {
        lock (Gate) {
          Directory.CreateDirectory(System.IO.Path.GetDirectoryName(Path));
          if (File.Exists(Path) && new FileInfo(Path).Length > 1024 * 1024) {
            string previous = Path + ".previous";
            if (File.Exists(previous)) File.Delete(previous);
            File.Move(Path, previous);
          }
          File.AppendAllText(Path, DateTimeOffset.Now.ToString("o") + " " + phase + " " + outcome + Environment.NewLine, new UTF8Encoding(false));
        }
      } catch { }
    }
  }

  public sealed class RouteManager {
    public const string Proxy = "http://127.0.0.1:17891";
    public const string Policy = @"Software\Policies\Claude";
    public const string DesktopFragment = @"\WindowsApps\Claude_";
    readonly string statePath;
    readonly string libraryPath;
    readonly JavaScriptSerializer json = new JavaScriptSerializer();
    public Snapshot State;
    public RouteManager(string path, string library = null) {
      statePath = path;
      libraryPath = library ?? System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Claude-3p\configLibrary");
      State = File.Exists(path) ? json.Deserialize<Snapshot>(File.ReadAllText(path)) : new Snapshot();
      if (State == null) throw new IOException("Не удалось прочитать сохранённые настройки панели.");
    }
    public static bool IsRunning() { return AgentMonitor.AnyRunning("claude", DesktopFragment); }
    public static bool HasMachinePolicy() {
      using (var key = Registry.LocalMachine.OpenSubKey(Policy)) {
        if (key == null) return false;
        foreach (string name in key.GetValueNames()) {
          var kind = key.GetValueKind(name);
          if (kind == RegistryValueKind.String || kind == RegistryValueKind.ExpandString || kind == RegistryValueKind.DWord) return true;
        }
        return false;
      }
    }
    Dictionary<string, object> ReadObject(string path) {
      if (!File.Exists(path)) return new Dictionary<string, object>();
      var value = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(path));
      if (value == null) throw new IOException("Некорректный файл конфигурации Claude.");
      return value;
    }
    string MetaPath { get { return System.IO.Path.Combine(libraryPath, "_meta.json"); } }
    string ProfilePath(string id) {
      Guid value;
      if (!Guid.TryParseExact(id, "D", out value)) throw new IOException("Некорректный идентификатор конфигурации Claude.");
      return System.IO.Path.Combine(libraryPath, id + ".json");
    }
    static string StringValue(Dictionary<string, object> values, string key) {
      object value;
      return values.TryGetValue(key, out value) ? value as string : null;
    }
    bool ManagedConflict() {
      if (HasMachinePolicy()) return true;
      using (var key = Registry.CurrentUser.OpenSubKey(Policy)) {
        if (key == null) return false;
        foreach (string name in key.GetValueNames()) {
          var kind = key.GetValueKind(name);
          if (kind == RegistryValueKind.String || kind == RegistryValueKind.ExpandString || kind == RegistryValueKind.DWord) return true;
        }
      }
      return false;
    }
    public bool IsConfigured() {
      if (ManagedConflict()) return false;
      string id = StringValue(ReadObject(MetaPath), "appliedId");
      if (String.IsNullOrEmpty(id)) return false;
      var profile = ReadObject(ProfilePath(id));
      return StringValue(profile, "egressProxyUrl") == Proxy && String.IsNullOrEmpty(StringValue(profile, "egressProxyPacUrl"));
    }
    public void Save() {
      string parent = System.IO.Path.GetDirectoryName(statePath);
      Directory.CreateDirectory(parent);
      AtomicWrite(statePath, json.Serialize(State));
    }
    public static void AtomicWrite(string path, string contents) {
      string temp = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
      File.WriteAllText(temp, contents, new UTF8Encoding(false));
      try { if (File.Exists(path)) File.Replace(temp, path, null); else File.Move(temp, path); }
      finally { if (File.Exists(temp)) File.Delete(temp); }
    }
    public void Enable() {
      if (State.Enabled) {
        if (!IsConfigured()) throw new InvalidOperationException("Настройка Claude изменена вне панели. Сначала отключи её здесь; чужое значение автоматически не перезаписывается.");
        return;
      }
      if (IsRunning()) throw new InvalidOperationException("Полностью закрой Claude через его меню выхода, затем включи настройку. Текущие сессии не будут завершены автоматически.");
      if (ManagedConflict()) throw new InvalidOperationException("У Claude есть управляемая политика. Панель не будет её переопределять.");
      var meta = ReadObject(MetaPath);
      if (meta.ContainsKey("hybridPointer")) throw new InvalidOperationException("Конфигурацией Claude управляет bootstrap-сервер. Панель её не изменит.");
      State.PreviousAppliedPresent = meta.ContainsKey("appliedId");
      State.PreviousApplied = StringValue(meta, "appliedId");
      State.ConfigId = State.PreviousApplied ?? Guid.NewGuid().ToString("D");
      string path = ProfilePath(State.ConfigId);
      State.CreatedProfile = !File.Exists(path);
      var profile = ReadObject(path);
      foreach (string name in new[] { "egressProxyUrl", "egressProxyPacUrl" }) {
        if (profile.ContainsKey(name) && profile[name] != null && !(profile[name] is string))
          throw new InvalidOperationException("Некорректный тип настройки прокси Claude. Изменения не выполнены.");
      }
      State.UrlPresent = profile.ContainsKey("egressProxyUrl");
      State.PacPresent = profile.ContainsKey("egressProxyPacUrl");
      State.Url = StringValue(profile, "egressProxyUrl");
      State.Pac = StringValue(profile, "egressProxyPacUrl");
      State.Enabled = true;
      Save();
      Directory.CreateDirectory(libraryPath);
      profile["egressProxyUrl"] = Proxy;
      profile.Remove("egressProxyPacUrl");
      AtomicWrite(path, json.Serialize(profile));
      meta["appliedId"] = State.ConfigId;
      AtomicWrite(MetaPath, json.Serialize(meta));
      if (!IsConfigured()) throw new IOException("Не удалось применить настройку Claude. Исходные значения сохранены для восстановления.");
    }
    public void Disable() {
      if (!State.Enabled) return;
      if (IsRunning()) throw new InvalidOperationException("Сначала полностью закрой Claude. Отключение не должно оставлять работающую сессию с прежним маршрутом.");
      var meta = ReadObject(MetaPath);
      string applied = StringValue(meta, "appliedId");
      if (applied != State.ConfigId && applied != State.PreviousApplied) throw new InvalidOperationException("Активная конфигурация Claude изменена вне панели. Она не будет перезаписана.");
      string path = ProfilePath(State.ConfigId);
      var profile = ReadObject(path);
      string now = StringValue(profile, "egressProxyUrl");
      string pac = StringValue(profile, "egressProxyPacUrl");
      if ((now != Proxy && now != State.Url) || (!String.IsNullOrEmpty(pac) && pac != State.Pac))
        throw new InvalidOperationException("Прокси Claude изменён другой программой. Панель сохранила резервную копию и не перезаписала чужую настройку.");
      if (State.UrlPresent) profile["egressProxyUrl"] = State.Url; else profile.Remove("egressProxyUrl");
      if (State.PacPresent) profile["egressProxyPacUrl"] = State.Pac; else profile.Remove("egressProxyPacUrl");
      AtomicWrite(path, json.Serialize(profile));
      if (State.PreviousAppliedPresent) meta["appliedId"] = State.PreviousApplied; else meta.Remove("appliedId");
      AtomicWrite(MetaPath, json.Serialize(meta));
      State.Enabled = false;
      Save();
    }
    public static bool ValidIp(string value) {
      IPAddress ip;
      if (String.IsNullOrWhiteSpace(value) || value.Length > 15) return false;
      string[] parts = value.Split('.');
      if (parts.Length != 4) return false;
      foreach (string part in parts) {
        byte number;
        if (part.Length == 0 || part.Length > 3 || (part.Length > 1 && part[0] == '0') || !Byte.TryParse(part, NumberStyles.None, CultureInfo.InvariantCulture, out number)) return false;
      }
      return IPAddress.TryParse(value, out ip) && ip.AddressFamily == AddressFamily.InterNetwork;
    }
    public static bool CanLaunch(bool configured, ProbeResult result, string expected) {
      return configured && result != null && result.Success && ValidIp(result.Ip) && result.Ip == expected;
    }
    public static async Task<ProbeResult> Probe(string proxy, string endpoint) {
      var watch = Stopwatch.StartNew();
      string stage = "local-proxy";
      try {
        var address = new Uri(proxy);
        using (var socket = new TcpClient()) {
          var opening = socket.ConnectAsync(address.Host, address.Port);
          if (await Task.WhenAny(opening, Task.Delay(1500)).ConfigureAwait(false) != opening) {
            ConnectionLog.Write(stage, "timeout");
            return new ProbeResult { ErrorCode = "local-timeout", Error = "Локальный прокси не ответил. Переподключи движок кнопкой «Подключить»." };
          }
          await opening.ConfigureAwait(false);
        }
        ConnectionLog.Write(stage, "ready");
        stage = "ip-service:" + new Uri(endpoint).Host;
        using (var handler = new HttpClientHandler { Proxy = new WebProxy(proxy), UseProxy = true, AllowAutoRedirect = false })
        using (var client = new HttpClient(handler)) {
          client.Timeout = TimeSpan.FromSeconds(6);
          client.DefaultRequestHeaders.CacheControl = new System.Net.Http.Headers.CacheControlHeaderValue { NoCache = true };
          using (var response = await client.GetAsync(endpoint).ConfigureAwait(false)) {
            if (!response.IsSuccessStatusCode) {
              ConnectionLog.Write(stage, "HTTP=" + (int)response.StatusCode);
              return new ProbeResult { ErrorCode = "http-" + (int)response.StatusCode, Error = "Сервис проверки IP вернул HTTP " + (int)response.StatusCode + "." };
            }
            if (response.Content.Headers.ContentLength > 128) throw new IOException("Некорректный ответ сервиса проверки IP.");
            string ip = (await response.Content.ReadAsStringAsync().ConfigureAwait(false)).Trim();
            if (!ValidIp(ip)) {
              ConnectionLog.Write(stage, "invalid-ip-response");
              return new ProbeResult { ErrorCode = "invalid-ip", Error = "Сервис проверки вернул некорректный IPv4." };
            }
            ConnectionLog.Write(stage, "ok IPv4=" + ip + " elapsed_ms=" + watch.ElapsedMilliseconds);
            return new ProbeResult { Success = true, Ip = ip, ElapsedMs = watch.ElapsedMilliseconds };
          }
        }
      } catch (Exception ex) {
        SocketException socketError = null;
        for (Exception inner = ex; inner != null; inner = inner.InnerException) if (inner is SocketException) socketError = (SocketException)inner;
        string code = ex is TaskCanceledException ? "timeout" : socketError != null ? socketError.SocketErrorCode.ToString() : ex.GetType().Name;
        ConnectionLog.Write(stage, "failed code=" + code + " elapsed_ms=" + watch.ElapsedMilliseconds);
        if (stage == "local-proxy") return new ProbeResult { ErrorCode = "local-" + code, Error = "Прокси не запущен или ещё запускается. Нажми «Подключить» и повтори проверку." };
        return new ProbeResult { ErrorCode = code, Error = ex is TaskCanceledException ? "Внешняя проверка не ответила за 6 секунд." : "Движок запущен, но внешний запрос не прошёл. Код: " + code + "." };
      }
    }
    public static async Task<ProbeResult> ProbeConnection() {
      var first = await Probe(Proxy, "https://api.ipify.org");
      if (first.Success) return first;
      await Task.Delay(500);
      return await Probe(Proxy, "https://checkip.amazonaws.com");
    }
  }

  public static class Fmt {
    static readonly CultureInfo Ru = CultureInfo.GetCultureInfo("ru-RU");

    public static string Bytes(long bytes) {
      double gb = bytes / 1073741824.0;
      return gb >= 1 ? gb.ToString("0.0", Ru) + " ГБ" : (bytes / 1048576.0).ToString("0", Ru) + " МБ";
    }

    public static string Span(TimeSpan span) {
      if (span.TotalMinutes < 1) return "<1 м";
      if (span.TotalHours < 1) return (int)span.TotalMinutes + " м";
      if (span.TotalDays < 1) return (int)span.TotalHours + " ч " + span.Minutes + " м";
      return (int)span.TotalDays + " д " + span.Hours + " ч";
    }

    public static string Short(TimeSpan span) {
      if (span.TotalHours < 1) return Math.Max(1, (int)span.TotalMinutes) + " м";
      if (span.TotalDays < 1) return (int)span.TotalHours + " ч";
      return (int)span.TotalDays + " д";
    }

    public static string Tokens(long count) {
      if (count >= 1000000) return (count / 1000000.0).ToString("0.0", Ru) + "M";
      if (count >= 1000) return (count / 1000.0).ToString("0", Ru) + "K";
      return count.ToString(Ru);
    }

    public static string Model(string model) {
      if (String.IsNullOrEmpty(model)) return null;
      return model.StartsWith("claude-", StringComparison.Ordinal) ? model.Substring(7) : model;
    }

    public static string Plural(long count, string one, string few, string many) {
      long tens = count % 100, units = count % 10;
      if (tens >= 11 && tens <= 14) return many;
      return units == 1 ? one : units >= 2 && units <= 4 ? few : many;
    }

    public static string Plan(string plan) {
      if (String.IsNullOrEmpty(plan)) return "Codex";
      return Char.ToUpperInvariant(plan[0]) + plan.Substring(1);
    }

    public static PointCollection Spark(List<double> values, int capacity, double width, double height) {
      var points = new PointCollection();
      if (values.Count > 0) {
        double min = values.Min(), max = values.Max();
        if (max - min < 1) { min -= 1; max += 1; }
        double step = width / (capacity - 1);
        double start = width - (values.Count - 1) * step;
        for (int i = 0; i < values.Count; i++)
          points.Add(new Point(start + i * step, height - 3 - (values[i] - min) / (max - min) * (height - 6)));
      }
      points.Freeze();
      return points;
    }
  }

  public sealed class Panel {
    sealed class Tween { public double From, To, Start, Duration; public Action<double> Apply; }

    static readonly int[] Ports = { CoreSession.Port, 17892 };
    readonly Window window;
    readonly RouteManager manager;
    readonly CoreSession core;
    readonly bool preview;
    readonly bool motion;
    readonly string shotPath;
    readonly string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    readonly string interfaceName = "Авто";
    readonly PanelView view = new PanelView();
    readonly List<AgentSpec> specs;
    ChromeSession chrome = new ChromeSession(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI Link", "Chrome"));
    Button chromeOpen, chromeSwitch;
    TextBlock chromeStatus;
    bool chromeChanging, chromeUnknown;
    int chromeRevision;

    readonly List<AgentView> agents = new List<AgentView>();
    readonly Dictionary<string, bool> installed = new Dictionary<string, bool>();
    readonly Dictionary<string, bool> wasRunning = new Dictionary<string, bool>();
    readonly ClaudeUsage claudeUsage;
    readonly List<double> latencyHistory = new List<double>();
    readonly FlowStage stage = new FlowStage();
    readonly ItemsControl agentList;
    readonly FrameworkElement exitAnchor;
    readonly Stopwatch clock = Stopwatch.StartNew();
    readonly Dictionary<string, Tween> tweens = new Dictionary<string, Tween>();
    readonly Dictionary<string, double> shown = new Dictionary<string, double>();
    readonly DispatcherTimer sampleTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
    readonly DispatcherTimer probeTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(30) };
    readonly DispatcherTimer insightTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(60) };
    readonly DispatcherTimer clockTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
    System.Windows.Forms.NotifyIcon tray;
    ProbeResult result;
    NetworkSample sample;
    ClaudeSessionInfo sessions = new ClaudeSessionInfo();
    CodexLimits codex = new CodexLimits();
    DateTime? checkedAt;
    double lastFrame;
    int frames;
    bool busy, probing, sampling, scanning, exiting, connectionRequested, warned, tunnelUp, adopted, claudeReadable = true;
    string coreError, adoptError, lastIp, lastHeadline;

    public Panel(RouteManager route, bool previewMode, string shot, Handover handover) {
      manager = route;
      shotPath = shot;
      preview = previewMode || shot != null;
      motion = SystemParameters.ClientAreaAnimation || shot != null;
      string root = AppDomain.CurrentDomain.BaseDirectory;
      core = new CoreSession(root, CoreSession.Port, new[] { 17892 });
      if (handover != null) {
        try { core.Adopt(handover.EnginePid, handover.TakeJob()); adopted = true; connectionRequested = true; }
        catch (Exception ex) { adoptError = ex.Message; ConnectionLog.Write("core", "adopt-failed type=" + ex.GetType().Name); }
      }
      specs = AgentCatalog.Load(root);
      claudeUsage = new ClaudeUsage(home);
      interfaceName = ReadInterfaceName(root) ?? interfaceName;
      using (var stream = File.OpenRead(Path.Combine(root, "Panel.xaml"))) window = (Window)XamlReader.Load(stream);
      window.DataContext = view;
      var area = SystemParameters.WorkArea;
      window.Width = Math.Min(window.Width, area.Width - 16);
      window.Height = Math.Min(window.Height, area.Height - 16);
      var right = (Grid)window.FindName("RightColumn");
      var layout = (Grid)window.FindName("Layout");
      var map = (CheckBox)window.FindName("Map");
      var diagram = (Grid)window.FindName("Diagram");
      Action arrange = delegate {
        bool narrow = window.ActualWidth < 965;
        bool show = map.IsChecked == true && window.ActualWidth >= 1190;
        map.Visibility = area.Width < 1216 ? Visibility.Collapsed : Visibility.Visible;
        diagram.Visibility = show ? Visibility.Visible : Visibility.Collapsed;
        layout.ColumnDefinitions[1].Width = new GridLength(show ? 230 : 0);
        layout.ColumnDefinitions[2].Width = new GridLength(narrow ? 0 : 374);
        Grid.SetRow(right, narrow ? 1 : 0);
        Grid.SetColumn(right, narrow ? 0 : 2);
        right.Margin = narrow ? new Thickness(0,14,0,0) : new Thickness(18,0,0,0);
        ((FrameworkElement)window.FindName("Totals")).Visibility = narrow ? Visibility.Collapsed : Visibility.Visible;
      };
      window.SizeChanged += delegate {
        if (window.ActualWidth < 1190 && map.IsChecked == true) map.IsChecked = false;
        arrange();
      };

      map.Unchecked += delegate { arrange(); };
      map.Checked += delegate {
        if (area.Width >= 1216) {
          window.Width = Math.Max(window.Width, 1200);
          window.Left = Math.Max(area.Left, Math.Min(window.Left, area.Right - window.Width));
        }
        arrange();
      };

      if (shotPath != null) {
        window.WindowStartupLocation = WindowStartupLocation.Manual;
        window.Left = -32000; window.Top = -32000;
        window.ShowActivated = false; window.ShowInTaskbar = false;
      } else {
        WindowChrome.SetWindowChrome(window, new WindowChrome { CaptionHeight = 0, GlassFrameThickness = new Thickness(0), ResizeBorderThickness = new Thickness(6), CornerRadius = new CornerRadius(0), UseAeroCaptionButtons = false });
        window.SourceInitialized += delegate { RoundCorners(); };
      }
      chromeOpen = (Button)window.FindName("ChromeOpen");
      chromeSwitch = (Button)window.FindName("ChromeSwitch");
      chromeStatus = (TextBlock)window.FindName("ChromeStatus");
      chromeOpen.Click += delegate { Act(delegate { return ChangeChrome(false); }); };
      chromeSwitch.Click += delegate { Act(delegate { return ChangeChrome(true); }); };
      if (chrome.Exe != null) {
        var logo = new AgentView(new AgentSpec { Exe = chrome.Exe, Accent = "#68D7FF" });
        ((Image)window.FindName("ChromeIcon")).Source = logo.Icon;
      }
      PaintChrome();
      agentList = (ItemsControl)window.FindName("AgentList");
      exitAnchor = (FrameworkElement)window.FindName("ExitAnchor");
      ((Border)window.FindName("StageHost")).Child = stage;
      stage.Motion = motion;

      foreach (var spec in specs) {
        var agent = new AgentView(spec);
        installed[spec.Id] = spec.Installed;
        agent.LaunchCommand = new RelayCommand(delegate { Act(delegate { return Launch(agent); }); }, delegate { return CanStart(agent); });
        agent.RestartCommand = new RelayCommand(delegate { Act(delegate { return Restart(agent); }); }, delegate { return !busy && !preview && agent.Running && AppsAllowed(); });
        agent.StopCommand = new RelayCommand(delegate { Act(delegate { return Stop(agent); }); }, delegate { return !busy && !preview && agent.Running; });
        agents.Add(agent);
        view.Agents.Add(agent);
        stage.Lanes.Add(new StageLane { Id = spec.Id, Accent = agent.Accent.Color });
      }
      view.ConnectCommand = new RelayCommand(delegate { Act(Connect); }, delegate { return !busy && !preview && (!tunnelUp || (result != null && !result.Success)); });
      view.DisconnectCommand = new RelayCommand(delegate { Act(Disconnect); }, delegate { return !busy && !preview && tunnelUp; });
      view.CheckCommand = new RelayCommand(delegate { Act(CheckAll); }, delegate { return !busy; });
      view.LogCommand = new RelayCommand(OpenLog);
      view.AcceptCommand = new RelayCommand(delegate { Act(Accept); }, delegate { return !busy && !preview && result != null && result.Success && result.Ip != manager.State.ExpectedIp; });
      view.RestoreCommand = new RelayCommand(delegate { Act(Restore); }, delegate { return !busy && !preview && manager.State.Enabled; });
      view.MinimizeCommand = new RelayCommand(delegate { window.WindowState = WindowState.Minimized; });
      view.HideCommand = new RelayCommand(delegate { window.Close(); });
      view.ModeTag = preview ? "Превью, только просмотр" : "";
      SeedFromLog();

      ((FrameworkElement)window.FindName("DragArea")).MouseLeftButtonDown += delegate(object sender, MouseButtonEventArgs args) {
        if (args.ClickCount == 2) { window.WindowState = window.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; return; }
        if (args.ButtonState == MouseButtonState.Pressed) window.DragMove();
      };
      agentList.MouseMove += delegate(object sender, MouseEventArgs args) {
        var element = args.OriginalSource as FrameworkElement;
        var agent = element != null ? element.DataContext as AgentView : null;
        stage.Highlight = agent != null ? agent.Spec.Id : null;
      };
      agentList.MouseLeave += delegate { stage.Highlight = null; };
      if (!preview) CreateTray();
      window.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs args) {
        if (exiting || preview) return;
        args.Cancel = true;
        window.Hide();
        tray.ShowBalloonTip(2500, "AI Link", "Туннель продолжает работать в трее.", System.Windows.Forms.ToolTipIcon.Info);
      };
      window.Closed += delegate {
        CompositionTarget.Rendering -= OnFrame;
        sampleTimer.Stop(); probeTimer.Stop(); insightTimer.Stop(); clockTimer.Stop();
        core.Dispose();
        if (tray != null) { tray.Visible = false; tray.Dispose(); }
      };
      sampleTimer.Tick += async delegate { await Sample(); };
      probeTimer.Tick += async delegate { await Probe(); };
      insightTimer.Tick += async delegate { await Insights(); };
      clockTimer.Tick += delegate { view.Clock = DateTime.Now.ToString("HH:mm:ss"); };
      window.Loaded += async delegate {
        view.Clock = DateTime.Now.ToString("HH:mm:ss");
        Intro();
        CompositionTarget.Rendering += OnFrame;
        ConnectionLog.Write("panel", preview ? "preview-started" : adopted ? "started-takeover" : "started");
        if (adopted) Event("Панель обновлена, туннель передан без обрыва", Palette.Ok);
        else if (!preview) {
          if (adoptError != null) Event("Перехват движка не удался: " + adoptError, Palette.Warn);
          busy = true; RefreshCommands();
          try {
            await core.Start();
            connectionRequested = true; coreError = null;
            ConnectionLog.Write("core", "started-shared");
            Event("Туннель запущен на портах 17891 и 17892", Palette.Ok);
          } catch (Exception ex) {
            coreError = ex.Message;
            ConnectionLog.Write("core", "start-failed type=" + ex.GetType().Name);
            Event("Туннель не запустился: " + ex.Message, Palette.Bad);
          } finally { busy = false; }
        } else Event("Превью: туннель и приложения только отображаются", Palette.Warn);
        await Sample();
        await Probe();
        await Insights();
        sampleTimer.Start(); probeTimer.Start(); insightTimer.Start(); clockTimer.Start();
        if (shotPath != null) {
          await Task.Delay(400);
          SyncLanes();
          stage.Warm(6);
          await Task.Delay(300);
          Shot();
        }
      };
    }

    public void Run() { new Application().Run(window); }

    void SeedFromLog() {
      string text;
      try {
        using (var stream = new FileStream(ConnectionLog.Path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
          int count = (int)Math.Min(1100 * 1024, stream.Length);
          stream.Seek(-count, SeekOrigin.End);
          var buffer = new byte[count];
          int read = 0, chunk;
          while (read < count && (chunk = stream.Read(buffer, read, count - read)) > 0) read += chunk;
          text = Encoding.UTF8.GetString(buffer, 0, read);
        }
      } catch (IOException) { return; }
      catch (UnauthorizedAccessException) { return; }
      var history = new List<EventLine>();
      foreach (string raw in text.Split('\n')) {
        string line = raw.Trim();
        int space = line.IndexOf(' ');
        DateTimeOffset when;
        if (space < 20 || !DateTimeOffset.TryParse(line.Substring(0, space), CultureInfo.InvariantCulture, DateTimeStyles.None, out when)) continue;
        string rest = line.Substring(space + 1);
        string[] words = rest.Split(' ');
        int elapsed = rest.IndexOf("elapsed_ms=", StringComparison.Ordinal);
        if (rest.StartsWith("ip-service:", StringComparison.Ordinal) && rest.Contains(" ok ") && elapsed > 0) {
          double ms;
          if (Double.TryParse(rest.Substring(elapsed + 11), NumberStyles.Integer, CultureInfo.InvariantCulture, out ms)) Push(latencyHistory, ms, 30);
          continue;
        }
        string phase = words[0], subject = words.Length > 1 ? words[1] : "";
        string label = null;
        if (phase == "core" && rest.Contains("started")) label = "Туннель запущен";
        else if (phase == "core" && rest.Contains("unexpected-exit")) label = "Движок неожиданно остановился";
        else if (phase == "core" && rest.Contains("disconnected")) label = "Туннель отключён вручную";
        else if (phase == "launch") label = NameOf(subject) + " запущен через туннель";
        else if (phase.EndsWith("-launch", StringComparison.Ordinal)) label = NameOf(phase.Substring(0, phase.Length - 7)) + " запущен через туннель";
        else if (phase == "close") label = NameOf(subject) + " закрыт из панели";
        else if (phase == "restart") label = NameOf(subject) + " перезапущен";
        else if (phase == "config" && rest.Contains("expected-ip")) label = "Принят новый ожидаемый IP";
        else if (phase == "takeover" && rest.Contains("old-panel-closed")) label = "Панель обновлена без обрыва";
        if (label != null) history.Add(new EventLine { Time = when.LocalDateTime.ToString(when.LocalDateTime.Date == DateTime.Today ? "HH:mm:ss" : "dd.MM HH:mm"), Text = label, Tone = Palette.Muted });
      }
      for (int i = Math.Max(0, history.Count - 6); i < history.Count; i++) view.Events.Insert(0, history[i]);
    }

    string NameOf(string id) {
      foreach (var spec in specs) if (String.Equals(spec.Id, id, StringComparison.OrdinalIgnoreCase)) return spec.Name;
      return id;
    }

    static string ReadInterfaceName(string root) {
      try {
        var values = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(Path.Combine(root, "transport.json")));
        object value;
        return values != null && values.TryGetValue("interface", out value) ? value as string : null;
      } catch (IOException) { return null; }
      catch (ArgumentException) { return null; }
      catch (InvalidOperationException) { return null; }
    }

    void RoundCorners() {
      IntPtr handle = new WindowInteropHelper(window).Handle;
      int round = 2, border = 0x00312519;
      DwmSetWindowAttribute(handle, 33, ref round, 4);
      DwmSetWindowAttribute(handle, 34, ref border, 4);
    }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr window, int attribute, ref int value, int size);

    void CreateTray() {
      tray = new System.Windows.Forms.NotifyIcon();
      tray.Icon = System.Drawing.Icon.ExtractAssociatedIcon(System.Reflection.Assembly.GetExecutingAssembly().Location);
      tray.Text = "AI Link · пульт нейросетей";
      tray.Visible = true;
      tray.DoubleClick += delegate { window.Dispatcher.Invoke(new Action(Show)); };
      var menu = new System.Windows.Forms.ContextMenuStrip();
      menu.Items.Add("Открыть панель", null, delegate { window.Dispatcher.Invoke(new Action(Show)); });
      menu.Items.Add("Завершить панель", null, delegate { window.Dispatcher.Invoke(new Action(delegate { exiting = true; window.Close(); })); });
      tray.ContextMenuStrip = menu;
    }

    void Show() { window.Show(); window.WindowState = WindowState.Normal; window.Activate(); }
    void Explain(string message) { MessageBox.Show(window, message, "AI Link", MessageBoxButton.OK, MessageBoxImage.Information); }
    bool Confirm(string message) { return MessageBox.Show(window, message, "AI Link", MessageBoxButton.YesNo, MessageBoxImage.Question) == MessageBoxResult.Yes; }

    void Event(string text, Brush tone) {
      view.Events.Insert(0, new EventLine { Time = DateTime.Now.ToString("HH:mm:ss"), Text = text, Tone = tone });
      while (view.Events.Count > 30) view.Events.RemoveAt(view.Events.Count - 1);
    }

    static DoubleAnimation Ease(double to, double seconds, double delay) {
      return new DoubleAnimation(to, TimeSpan.FromSeconds(seconds)) { BeginTime = TimeSpan.FromSeconds(delay), EasingFunction = CubicBezierEase.Out };
    }

    void Intro() {
      if (!motion || shotPath != null) return;
      var blocks = new[] { (UIElement)window.FindName("HeadlineBlock"), agentList, (UIElement)((FrameworkElement)window.FindName("StageHost")).Parent, (UIElement)window.FindName("RightColumn") };
      for (int i = 0; i < blocks.Length; i++) {
        var move = new TranslateTransform(0, 8);
        blocks[i].RenderTransform = move;
        blocks[i].Opacity = 0;
        blocks[i].BeginAnimation(UIElement.OpacityProperty, Ease(1, 0.4, i * 0.05));
        move.BeginAnimation(TranslateTransform.YProperty, Ease(0, 0.4, i * 0.05));
      }
    }

    void HeadlineChanged() {
      if (!motion || shotPath != null) return;
      var block = (UIElement)window.FindName("HeadlineBlock");
      block.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(0.35, 1, TimeSpan.FromSeconds(0.2)) { EasingFunction = CubicBezierEase.Out });
    }

    void OnFrame(object sender, EventArgs args) {
      double now = clock.Elapsed.TotalSeconds;
      double dt = lastFrame == 0 ? 0 : now - lastFrame;
      lastFrame = now;
      RunTweens(now);
      if (!window.IsVisible || window.WindowState == WindowState.Minimized) return;
      if (!stage.IsVisible) { frames = 0; return; }
      if (frames++ % 30 == 0) SyncLanes();
      stage.Frame(dt);
    }

    void SyncLanes() {
      for (int i = 0; i < stage.Lanes.Count; i++) {
        var container = agentList.ItemContainerGenerator.ContainerFromIndex(i) as FrameworkElement;
        if (container == null || container.ActualHeight <= 0) continue;
        stage.Lanes[i].Y = container.TranslatePoint(new Point(0, container.ActualHeight / 2), stage).Y;
      }
      if (exitAnchor.ActualHeight > 0) stage.ExitY = exitAnchor.TranslatePoint(new Point(0, exitAnchor.ActualHeight / 2), stage).Y;
    }

    void TweenTo(string key, double target, double seconds, Action<double> apply) {
      double from;
      if (!shown.TryGetValue(key, out from)) from = 0;
      Tween running;
      bool active = tweens.TryGetValue(key, out running);
      if (active && running.To == target) return;
      if (!motion || shotPath != null || (!active && Math.Abs(from - target) < 1e-9)) {
        tweens.Remove(key);
        shown[key] = target;
        apply(target);
        return;
      }
      tweens[key] = new Tween { From = from, To = target, Start = clock.Elapsed.TotalSeconds, Duration = seconds, Apply = apply };
    }

    void RunTweens(double now) {
      if (tweens.Count == 0) return;
      var finished = new List<string>();
      foreach (var pair in tweens) {
        var tween = pair.Value;
        double progress = Math.Min(1, (now - tween.Start) / tween.Duration);
        double value = tween.From + (tween.To - tween.From) * CubicBezierEase.Out.Solve(progress);
        shown[pair.Key] = value;
        tween.Apply(value);
        if (progress >= 1) finished.Add(pair.Key);
      }
      foreach (string key in finished) tweens.Remove(key);
    }

    void PaintChrome() {
      bool ready = !busy && !preview && !chromeChanging && chrome.Exe != null;
      chromeSwitch.IsEnabled = ready;
      chromeOpen.IsEnabled = ready && (!chrome.Vpn || AppsAllowed() || chromeUnknown);
      chromeSwitch.Content = chrome.Vpn ? "VPN вкл." : "VPN выкл.";
      chromeSwitch.Tag = chrome.Vpn ? "on" : "off";
      chromeSwitch.Background = Palette.Make(chrome.Vpn ? "#16648B" : "#36445B");
      chromeSwitch.ToolTip = chrome.Vpn ? "Выключить VPN только для Chrome" : "Включить VPN только для Chrome";
      chromeOpen.Content = chrome.Running ? "Новое окно" : "Открыть";
      chromeStatus.Foreground = Palette.Make("#B7C7DE");
      if (chrome.Exe == null) chromeStatus.Text = "Chrome не найден";
      else if (chromeChanging) chromeStatus.Text = "Проверяю режим Chrome…";
      else if (chromeUnknown) chromeStatus.Text = "Не удалось проверить профиль";
      else if (chrome.Vpn && chrome.Direct > 0) {
        chromeStatus.Text = "Прямых TCP-соединений · " + chrome.Direct;
        chromeStatus.Foreground = Palette.Warn;
      } else if (chrome.Vpn && !AppsAllowed()) chromeStatus.Text = "VPN недоступен · проверьте туннель";
      else if (!chrome.Running) chromeStatus.Text = "Отдельный профиль AI Link";
      else if (!chrome.Vpn) chromeStatus.Text = "Открыт без VPN · напрямую";
      else chromeStatus.Text = chrome.Tunnel > 0 ? "Через VPN · TCP " + chrome.Tunnel : "Открыт · нет активных TCP-соединений";
    }

    async Task ChangeChrome(bool toggle) {
      chromeRevision++;
      try {
        bool displayedMode = chrome.Vpn;
        chrome = await Task.Run(() => chrome.Inspect());
        chromeUnknown = false;
        if (displayedMode != chrome.Vpn) {
          Explain("Режим Chrome изменился. Проверьте переключатель и повторите действие.");
          return;
        }
        bool vpn = toggle ? !chrome.Vpn : chrome.Vpn;
        if (toggle && !chrome.Running) {
          chrome.Vpn = vpn;
          return;
        }
        if (toggle && !Confirm("Перезапустить Chrome " + (vpn ? "через VPN" : "без VPN") +
            "? Закроются только окна профиля AI Link. Chrome попробует восстановить вкладки. Сохраните данные форм и дождитесь завершения загрузок.")) return;
        chromeChanging = true;
        PaintChrome();
        if (vpn) {
          while (probing) await Task.Delay(100);
          await Probe();
          if (!AppsAllowed()) { Explain("Chrome не запущен. " + BlockReason()); return; }
        }
        if (toggle) await Task.Run(() => chrome.CloseForSwitch());
        if (vpn && (!ComputeTunnelUp() || !AppsAllowed())) throw new InvalidOperationException("Туннель недоступен.");
        chrome = await chrome.Open(vpn, toggle);
        Event(vpn ? "Chrome запущен с прокси AI Link" : "Chrome открыт без VPN", Palette.Info);
      } finally {
        chromeChanging = false;
        chromeRevision++;
        PaintChrome();
      }
    }

    void RefreshCommands() {
      PaintChrome();
      foreach (var command in new[] { view.ConnectCommand, view.DisconnectCommand, view.CheckCommand, view.AcceptCommand, view.RestoreCommand }) command.Refresh();
      foreach (var agent in agents) { agent.LaunchCommand.Refresh(); agent.RestartCommand.Refresh(); agent.StopCommand.Refresh(); }
      view.ConnectLabel = tunnelUp && result != null && !result.Success ? "Повторить" : "Подключить";
    }

    async void Act(Func<Task> action) {
      if (busy) return;
      busy = true;
      RefreshCommands();
      try { await action(); }
      catch (Exception ex) { ConnectionLog.Write("action", "failed type=" + ex.GetType().Name); Explain(ex.Message); }
      finally { busy = false; RefreshCommands(); }
    }

    bool AppsAllowed() { return tunnelUp && RouteManager.CanLaunch(true, result, manager.State.ExpectedIp); }

    string BlockReason() {
      if (!tunnelUp) return "туннель выключен";
      if (result == null) return "идёт проверка";
      if (!result.Success) return "нет выхода в сеть";
      return "IP изменился";
    }

    bool CanStart(AgentView agent) {
      bool isInstalled;
      installed.TryGetValue(agent.Spec.Id, out isInstalled);
      return !busy && !preview && isInstalled && !agent.Running && AppsAllowed() && (agent.Spec.Kind != "claude" || claudeReadable);
    }

    bool ComputeTunnelUp() { return preview ? TcpTable.ListenerPid(CoreSession.Port) > 0 : core.Running; }
    int EnginePid() { return preview ? TcpTable.ListenerPid(CoreSession.Port) : core.ProcessId; }

    void WatchCore() {
      if (preview || !connectionRequested || core.Running) return;
      core.Stop();
      connectionRequested = false;
      string code = core.LastExitCode.HasValue ? core.LastExitCode.Value.ToString(CultureInfo.InvariantCulture) : "неизвестен";
      coreError = "Движок неожиданно остановился. Код: " + code + ". Нажми «Подключить».";
      ConnectionLog.Write("core", "unexpected-exit code=" + code);
      Event(coreError, Palette.Bad);
      tray.ShowBalloonTip(6000, "AI Link", coreError, System.Windows.Forms.ToolTipIcon.Warning);
    }

    static void Push(List<double> history, double value, int capacity) {
      history.Add(value);
      while (history.Count > capacity) history.RemoveAt(0);
    }

    async Task Sample() {
      if (sampling) return;
      sampling = true;
      try {
        WatchCore();
        tunnelUp = ComputeTunnelUp();
        int enginePid = tunnelUp ? EnginePid() : 0;
        var list = specs;
        string userHome = home;
        sample = await Task.Run(() => AgentMonitor.Sample(list, Ports, enginePid));
        if (!busy) {
          int revision = chromeRevision;
          var current = chrome;
          try {
            var observed = await Task.Run(() => current.Inspect());
            if (revision == chromeRevision) { chrome = observed; chromeUnknown = false; }
          } catch (Exception) { if (revision == chromeRevision) chromeUnknown = true; }
        }
        sessions = await Task.Run(() => ClaudeUsage.Sessions(userHome));
        Render();
      } catch (Exception ex) { ConnectionLog.Write("monitor", "failed type=" + ex.GetType().Name); }
      finally { sampling = false; }
    }

    async Task Probe() {
      if (probing) return;
      probing = true;
      try {
        WatchCore();
        tunnelUp = ComputeTunnelUp();
        result = tunnelUp ? await RouteManager.ProbeConnection() : new ProbeResult { ErrorCode = "core-stopped", Error = coreError ?? "Туннель выключен. Нажми «Подключить»." };
        checkedAt = DateTime.Now;
        try { manager.IsConfigured(); claudeReadable = true; }
        catch (Exception ex) { claudeReadable = false; ConnectionLog.Write("claude-config", "read-failed type=" + ex.GetType().Name); }
        if (result.Success) {
          Push(latencyHistory, result.ElapsedMs, 30);
          if (lastIp != null && lastIp != result.Ip) Event("Внешний IP сменился: " + lastIp + " → " + result.Ip, Palette.Warn);
          lastIp = result.Ip;
        }
        bool matching = result.Success && result.Ip == manager.State.ExpectedIp;
        if (tunnelUp && !matching && !warned && !String.IsNullOrEmpty(manager.State.ExpectedIp)) {
          string text = !result.Success ? "Внешняя проверка не прошла: " + result.Error : "Внешний IP отличается от сохранённого. Запуск из панели заблокирован.";
          Event(text, Palette.Warn);
          if (tray != null) tray.ShowBalloonTip(6000, "AI Link · проверь подключение", text, System.Windows.Forms.ToolTipIcon.Warning);
          warned = true;
        }
        if (!tunnelUp || matching) warned = false;
        Render();
      } catch (Exception ex) {
        result = null;
        ConnectionLog.Write("probe", "failed type=" + ex.GetType().Name);
        Event("Проверка не выполнена: " + ex.Message, Palette.Bad);
      } finally { probing = false; RefreshCommands(); }
    }

    async Task Insights() {
      if (scanning) return;
      scanning = true;
      try {
        var usage = claudeUsage;
        string userHome = home;
        await Task.Run(() => usage.Scan());
        codex = await Task.Run(() => CodexLimits.Read(userHome));
        foreach (var spec in specs) installed[spec.Id] = spec.Installed;
        Render();
      } catch (Exception ex) { ConnectionLog.Write("insights", "failed type=" + ex.GetType().Name); }
      finally { scanning = false; }
    }

    async Task CheckAll() {
      await Probe();
      await Sample();
      await Insights();
    }

    void Render() {
      bool probed = result != null;
      bool success = probed && result.Success;
      string expected = manager.State.ExpectedIp;
      bool matching = success && result.Ip == expected;
      bool allowed = AppsAllowed();

      if (!tunnelUp) stage.State = 0;
      else if (!probed || !success || !matching) stage.State = 2;
      else stage.State = 1;
      view.Uptime = tunnelUp && sample != null && sample.EngineStartedUtc.HasValue ? Fmt.Span(DateTime.UtcNow - sample.EngineStartedUtc.Value) : "—";
      view.Server = tunnelUp && sample != null && sample.Server != null ? sample.Server : "—";
      view.Adapter = !tunnelUp ? "—" : sample != null && sample.LocalAddress != null ? interfaceName + " · " + sample.LocalAddress : interfaceName;
      view.Ports = tunnelUp ? "17891 · 17892" : "закрыты";

      view.Ip = success ? result.Ip : tunnelUp && probed ? "нет ответа" : "—";
      if (!probed) { view.IpPill = "проверка"; view.IpPillBrush = Palette.Muted; }
      else if (matching) { view.IpPill = "IP подтверждён"; view.IpPillBrush = Palette.Ok; }
      else if (success) { view.IpPill = "ожидался " + (expected ?? "—"); view.IpPillBrush = Palette.Warn; }
      else if (tunnelUp) { view.IpPill = "нет ответа"; view.IpPillBrush = Palette.Bad; }
      else { view.IpPill = "туннель выключен"; view.IpPillBrush = Palette.Muted; }

      if (success) TweenTo("latency", result.ElapsedMs, 0.4, delegate(double v) { view.Latency = Math.Round(v).ToString(CultureInfo.InvariantCulture) + " мс"; });
      else view.Latency = "—";
      view.LatencySub = latencyHistory.Count > 0
        ? "В среднем " + (int)latencyHistory.Average() + " мс за " + latencyHistory.Count + " " + Fmt.Plural(latencyHistory.Count, "проверку", "проверки", "проверок") + (checkedAt.HasValue ? " · " + checkedAt.Value.ToString("HH:mm") : "")
        : "Ждёт первой проверки";
      view.LatencyPoints = Fmt.Spark(latencyHistory, 30, 302, 32);

      int found = 0, running = 0;

      var directNames = new List<string>();
      for (int i = 0; i < agents.Count; i++) {
        var agent = agents[i];
        RenderAgent(agent, stage.Lanes[i], allowed);
        bool isInstalled;
        installed.TryGetValue(agent.Spec.Id, out isInstalled);
        if (isInstalled) found++;
        AgentSample s;
        if (sample == null || !sample.Agents.TryGetValue(agent.Spec.Id, out s)) continue;
        if (s.Direct > 0) directNames.Add(agent.Name + " (" + s.Direct + ")");
        if (agent.Running) running++;
      }
      if (chrome.Exe != null) found++;
      if (chrome.Running) {
        running++;
        if (chrome.Vpn && chrome.Direct > 0) directNames.Add("Chrome (" + chrome.Direct + ")");
      }
      int connections = sample != null ? sample.TunnelConnections : 0;
      stage.TunnelConnections = connections;
      view.KpiFound = Fmt.Plural(running, "активна", "активны", "активны") + " из " + found;
      TweenTo("kpi.running", running, 0.4, delegate(double v) { view.KpiRunning = Math.Round(v).ToString(CultureInfo.InvariantCulture); });
      TweenTo("kpi.conn", connections, 0.4, delegate(double v) { view.KpiConn = Math.Round(v).ToString(CultureInfo.InvariantCulture); });
      TweenTo("kpi.direct", directNames.Count, 0.4, delegate(double v) { view.KpiDirect = Math.Round(v).ToString(CultureInfo.InvariantCulture); });
      view.KpiDirectBrush = directNames.Count > 0 ? (Brush)Palette.Bad : Palette.Muted;

      string headline;
      if (!tunnelUp) { headline = "Туннель выключен"; view.HeadlineBrush = Palette.Bad; view.Detail = "Для запуска через VPN нажмите «Подключить»."; }
      else if (!probed) { headline = "Проверяю туннель"; view.HeadlineBrush = Palette.Muted; view.Detail = "Запрашиваю внешний IP через движок"; }
      else if (!success) { headline = "Туннель не выходит в интернет"; view.HeadlineBrush = Palette.Warn; view.Detail = result.Error; }
      else if (String.IsNullOrEmpty(expected)) { headline = "Подтвердите адрес VPN"; view.HeadlineBrush = Palette.Warn; view.Detail = "Сверьте " + result.Ip + " с адресом вашего VPN и нажмите «Принять IP»."; }
      else if (!matching) { headline = "Внешний IP изменился"; view.HeadlineBrush = Palette.Warn; view.Detail = "Ожидался " + expected + ", сейчас " + result.Ip + ". Запуск закрыт, пока не примешь новый адрес."; }
      else if (directNames.Count > 0) { headline = "Есть прямые соединения"; view.HeadlineBrush = Palette.Bad; view.Detail = "Напрямую: " + String.Join(", ", directNames) + ". Перезапустите приложение и проверьте маршрут."; }
      else if (running == 0) { headline = "Туннель готов"; view.HeadlineBrush = Palette.Ok; view.Detail = "Выберите приложение для запуска."; }
      else { headline = "Туннель работает"; view.HeadlineBrush = Palette.Ok; view.Detail = "У приложений с VPN нет прямых TCP-соединений."; }
      if (chrome.Running && !chrome.Vpn && matching && directNames.Count == 0)
        view.Detail = "Chrome работает напрямую. VPN для него выключен.";
      view.Headline = headline;
      if (lastHeadline != null && lastHeadline != headline) HeadlineChanged();
      lastHeadline = headline;
      RefreshCommands();
    }

    void RenderAgent(AgentView agent, StageLane lane, bool allowed) {
      var spec = agent.Spec;
      bool isInstalled;
      installed.TryGetValue(spec.Id, out isInstalled);
      AgentSample s = null;
      if (sample != null) sample.Agents.TryGetValue(spec.Id, out s);
      bool isRunning = s != null && s.AppPids.Count > 0;
      bool before;
      if (s != null) {
        if (wasRunning.TryGetValue(spec.Id, out before) && before != isRunning)
          Event(spec.Name + (isRunning ? " запущен" : " закрыт"), isRunning ? (Brush)Palette.Info : Palette.Muted);
        wasRunning[spec.Id] = isRunning;
      }
      int processes = s != null ? s.Processes : 0, tunnel = s != null ? s.Tunnel : 0, direct = s != null ? s.Direct : 0, total = tunnel + direct;
      agent.HasDirect = direct > 0;
      agent.Installed = isInstalled;
      agent.Running = isRunning;
      agent.CardOpacity = isInstalled ? 1 : 0.5;
      if (isRunning) agent.StatsText = Fmt.Bytes(s.Memory) + (spec.Kind == "claude" && sessions.Live > 0 ? " · Code " + sessions.Busy + "/" + sessions.Live : s.StartedUtc.HasValue ? " · " + Fmt.Short(DateTime.UtcNow - s.StartedUtc.Value) : "");
      else if (processes > 0) agent.StatsText = "в фоне";
      else agent.StatsText = "";

      SolidColorBrush tone;
      if (!isInstalled) { agent.RouteText = "не найден"; tone = Palette.Dim; }
      else if (processes == 0) { agent.RouteText = "выкл"; tone = Palette.Dim; }
      else if (total == 0) { agent.RouteText = "без сети"; tone = Palette.Muted; }
      else if (direct == 0) { agent.RouteText = "VPN " + tunnel; tone = Palette.Ok; }
      else if (tunnel == 0) { agent.RouteText = "напрямую " + direct; tone = Palette.Bad; }
      else { agent.RouteText = "VPN " + tunnel + " · напрямую " + direct; tone = Palette.Warn; }
      agent.RouteBrush = tone;

      string hint;
      if (!isInstalled) hint = "Не найден на диске";
      else if (!isRunning) hint = allowed ? "Готов к запуску" : "Запуск закрыт: " + BlockReason();
      else if (direct > 0 && tunnel == 0) hint = "Вне туннеля";
      else if (direct > 0) hint = "Часть соединений вне туннеля";
      else if (tunnel == 0) hint = "Запущен, сеть не использует";
      else hint = "TCP через прокси";
      agent.Line1 = hint;
      agent.Line2 = spec.Vendor + (processes > 0 ? "\n" + processes + " " + Fmt.Plural(processes, "процесс", "процесса", "процессов") : "") + "\n" + spec.ExePath;

      if (spec.Kind == "claude") {
        if (claudeUsage.Replies > 0)
          agent.Line1 = "Сегодня " + claudeUsage.Replies + " " + Fmt.Plural(claudeUsage.Replies, "ответ", "ответа", "ответов") + " · " + Fmt.Tokens(claudeUsage.OutputTokens) + " токенов";
        string model = Fmt.Model(claudeUsage.Model);
        agent.Line2 = spec.Vendor + "\nСегодня, токены вывода Claude Code" + (model != null ? "\nМодель " + model : "") + (sessions.Names.Count > 0 ? "\nСессии: " + String.Join(" · ", sessions.Names) : "") + "\n" + hint;
      } else if (spec.Kind == "chatgpt" && codex.Found) {
        agent.Line1 = "5 ч " + Math.Round(codex.PrimaryPercent) + "% · неделя " + Math.Round(codex.SecondaryPercent) + "% · " + Fmt.Plan(codex.Plan);
        string reset = codex.PrimaryResetUtc.HasValue ? "Лимит 5 ч сбросится через " + Fmt.Span(codex.PrimaryResetUtc.Value - DateTime.UtcNow)
          : codex.SecondaryResetUtc.HasValue ? "Недельный лимит сбросится через " + Fmt.Span(codex.SecondaryResetUtc.Value - DateTime.UtcNow) : "Лимиты свободны";
        agent.Line2 = spec.Vendor + (codex.Model != null ? "\nМодель " + codex.Model : "") + "\nИспользовано лимитов Codex · " + reset + "\n" + hint;
      }
      if (direct > 0) agent.Line2 += "\nПрямые TCP-соединения\n" + String.Join("\n", s.Endpoints);
      lane.Running = isRunning;
      lane.Tunnel = tunnel;
      lane.Direct = direct;
    }

    static bool AppRunning(AgentSpec spec) { return AgentMonitor.AppProcesses(spec).Count > 0; }

    void StartApp(AgentSpec spec) {
      if (spec.Kind == "claude") {
        if (!manager.IsConfigured()) { manager.Enable(); Event("Прокси Claude направлен в туннель", Palette.Info); }
        using (Process.Start(new ProcessStartInfo(spec.ExePath) { UseShellExecute = true })) { }
      } else {
        using (Process.Start(ProxyLauncher.BuildStartInfo(spec.ExePath, RouteManager.Proxy, spec.Kind == "chatgpt"))) { }
      }
    }

    async Task StartAndConfirm(AgentSpec spec) {
      StartApp(spec);
      bool confirmed = false;
      for (int i = 0; i < 30 && !confirmed; i++) {
        await Task.Delay(200);
        confirmed = await Task.Run(() => AppRunning(spec));
      }
      ConnectionLog.Write("launch", spec.Id + (confirmed ? " process-confirmed proxy-scoped" : " requested-process-not-yet-visible"));
      Event(spec.Name + (confirmed ? " · запущен с настройками прокси" : " · запуск передан Windows"), Palette.Info);
      await Sample();
    }

    async Task Launch(AgentView agent) {
      await Probe();
      if (!AppsAllowed()) { Explain("Запуск остановлен: " + BlockReason() + "."); return; }
      var spec = agent.Spec;
      if (await Task.Run(() => AppRunning(spec))) { Explain(spec.Name + " уже запущен. Чтобы пустить его через туннель, нажми «Перезапустить»."); return; }
      await StartAndConfirm(spec);
    }

    string CloseWarning(AgentSpec spec) {
      return spec.Kind == "claude" ? " Сессии Claude Code внутри приложения тоже остановятся." : "";
    }

    async Task Restart(AgentView agent) {
      var spec = agent.Spec;
      if (!Confirm("Перезапустить " + spec.Name + " через туннель? Приложение закроется полностью, незавершённые ответы прервутся." + CloseWarning(spec))) return;
      await Probe();
      if (!AppsAllowed()) { Explain("Перезапуск остановлен: " + BlockReason() + "."); return; }
      int left = await Task.Run(() => CloseApp(spec));
      ConnectionLog.Write("restart", spec.Id + " closed remaining=" + left);
      if (left > 0) { Explain(spec.Name + " закрылся не полностью (" + left + " проц.). Перезапуск отменён."); await Sample(); return; }
      await Task.Delay(700);
      await StartAndConfirm(spec);
    }

    async Task Stop(AgentView agent) {
      var spec = agent.Spec;
      if (!Confirm("Полностью закрыть " + spec.Name + "? Незавершённые ответы и задачи прервутся." + CloseWarning(spec))) return;
      int left = await Task.Run(() => CloseApp(spec));
      ConnectionLog.Write("close", spec.Id + " remaining=" + left);
      Event(left == 0 ? spec.Name + " · закрыт из панели" : spec.Name + " · не закрылись " + left + " проц.", left == 0 ? (Brush)Palette.Muted : Palette.Warn);
      await Sample();
    }

    static int CloseApp(AgentSpec spec) {
      foreach (int pid in AgentMonitor.AppProcesses(spec)) {
        try { using (var process = Process.GetProcessById(pid)) if (process.MainWindowHandle != IntPtr.Zero) process.CloseMainWindow(); }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
      }
      var watch = Stopwatch.StartNew();
      List<int> left;
      while ((left = AgentMonitor.AppProcesses(spec)).Count > 0 && watch.ElapsedMilliseconds < 4000) Thread.Sleep(250);
      if (left.Count == 0) return 0;
      foreach (int pid in left) {
        try { using (var process = Process.GetProcessById(pid)) process.Kill(); }
        catch (ArgumentException) { }
        catch (InvalidOperationException) { }
        catch (System.ComponentModel.Win32Exception) { }
      }
      watch.Restart();
      while ((left = AgentMonitor.AppProcesses(spec)).Count > 0 && watch.ElapsedMilliseconds < 3000) Thread.Sleep(250);
      return left.Count;
    }

    async Task Connect() {
      try {
        if (core.Running) { connectionRequested = false; await Task.Run(() => core.Stop()); }
        await core.Start();
        connectionRequested = true;
        coreError = null;
        ConnectionLog.Write("core", "connected-by-user");
        Event("Туннель подключён", Palette.Ok);
      } catch (Exception ex) {
        coreError = ex.Message;
        ConnectionLog.Write("core", "connect-failed type=" + ex.GetType().Name);
        Event("Подключение не удалось: " + ex.Message, Palette.Bad);
        Explain(ex.Message);
      }
      await Sample();
      await Probe();
    }

    async Task Disconnect() {
      if (!Confirm("Отключить туннель? Приложения и Chrome в режиме VPN потеряют связь до повторного подключения.")) return;
      connectionRequested = false;
      coreError = null;
      await Task.Run(() => core.Stop());
      ConnectionLog.Write("core", "disconnected-by-user");
      Event("Туннель отключён вручную", Palette.Muted);
      await Sample();
      await Probe();
    }

    async Task Accept() {
      await Probe();
      if (result == null || !result.Success) return;
      string observed = result.Ip;
      if (!Confirm("Сохранить " + observed + " как ожидаемый IP для всех нейросетей? Это не закрепляет адрес у VPN-провайдера.")) return;
      manager.State.ExpectedIp = observed;
      manager.Save();
      ConnectionLog.Write("config", "expected-ip-accepted");
      Event("Ожидаемый IP: " + observed, Palette.Info);
      await Probe();
    }

    async Task Restore() {
      manager.Disable();
      ConnectionLog.Write("config", "original-claude-settings-restored");
      Event("Прокси Claude сброшен к исходным настройкам", Palette.Muted);
      await Probe();
    }

    void OpenLog() {
      try {
        ConnectionLog.Write("panel", "log-opened");
        using (Process.Start(new ProcessStartInfo("notepad.exe", "\"" + ConnectionLog.Path + "\"") { UseShellExecute = true })) { }
      } catch (Exception ex) { Explain(ex.Message); }
    }

    void Shot() {
      try {
        var root = (FrameworkElement)window.FindName("Root");
        root.UpdateLayout();
        var bitmap = new RenderTargetBitmap((int)Math.Ceiling(root.ActualWidth), (int)Math.Ceiling(root.ActualHeight), 96, 96, PixelFormats.Pbgra32);
        bitmap.Render(root);
        var encoder = new PngBitmapEncoder();
        encoder.Frames.Add(BitmapFrame.Create(bitmap));
        using (var file = File.Create(shotPath)) encoder.Save(file);
      } finally { exiting = true; window.Close(); }
    }
  }

  public static class Program {
    const string MutexName = @"Local\AILink.UserPanel";

    [STAThread]
    public static int Main(string[] args) {
      try {
        ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
        string root = AppDomain.CurrentDomain.BaseDirectory;
        var manager = new RouteManager(Path.Combine(root, "state.json"));
        string command = args.Length > 0 ? args[0] : null;
        bool previewMode = command == "--preview";
        string shot = command == "--shot" && args.Length > 1 ? Path.GetFullPath(args[1]) : null;
        if (command == "--self-test") return Tests.Run(root);
        if (command == "--probe") {
          var probe = RouteManager.ProbeConnection().GetAwaiter().GetResult();
          File.WriteAllText(Path.Combine(root, "probe-result.json"), new JavaScriptSerializer().Serialize(probe));
          return probe.Success ? 0 : 2;
        }
        if (command == "--enable") { manager.Enable(); return 0; }
        if (command == "--disable") { manager.Disable(); return 0; }
        if (command == "--takeover-check") {
          using (var handover = Handover.Prepare(root))
            File.WriteAllText(Path.Combine(root, "takeover-check.txt"), "OK engine=" + handover.EnginePid + " panel=" + handover.PanelPid);
          return 0;
        }
        if (command == "--takeover") return Takeover(root, manager);
        if (command != null && !previewMode && shot == null) throw new ArgumentException("Неизвестная команда.");
        bool created;
        string name = previewMode || shot != null ? @"Local\AILink.Preview" : MutexName;
        using (var mutex = new Mutex(true, name, out created)) {
          if (!created) { MessageBox.Show("AI Link уже работает. Открой панель двойным щелчком по значку в трее.", "AI Link"); return 0; }
          new Panel(manager, previewMode, shot, null).Run();
        }
        return 0;
      } catch (Exception ex) {
        File.WriteAllText(Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "last-error.txt"), ex.ToString());
        if (args.Length == 0 || args[0] == "--preview" || args[0] == "--takeover") MessageBox.Show(ex.Message, "AI Link", MessageBoxButton.OK, MessageBoxImage.Error);
        return 1;
      }
    }

    static int Takeover(string root, RouteManager manager) {
      Handover handover;
      try { handover = Handover.Prepare(root); }
      catch (Exception ex) {
        ConnectionLog.Write("takeover", "refused type=" + ex.GetType().Name);
        MessageBox.Show("Обновление без обрыва невозможно: " + ex.Message, "AI Link", MessageBoxButton.OK, MessageBoxImage.Warning);
        return 2;
      }
      using (handover) {
        ConnectionLog.Write("takeover", "job-acquired engine=" + handover.EnginePid + " panel=" + handover.PanelPid);
        handover.ReleaseOldPanel();
        ConnectionLog.Write("takeover", "old-panel-closed engine-alive");
        using (var mutex = new Mutex(false, MutexName)) {
          bool owned;
          try { owned = mutex.WaitOne(5000); } catch (AbandonedMutexException) { owned = true; }
          if (!owned) throw new InvalidOperationException("Старая панель не освободила блокировку.");
          new Panel(manager, false, null, handover).Run();
        }
      }
      return 0;
    }
  }

  public static class Tests {
    static void Check(bool condition, string message) { if (!condition) throw new Exception(message); }

    public static int Run(string root) {
      var success = new ProbeResult { Success = true, Ip = "192.0.2.10" };
      var changed = new ProbeResult { Success = true, Ip = "192.0.2.20" };
      Check(RouteManager.CanLaunch(true, success, success.Ip), "Matching route rejected");
      Check(!RouteManager.CanLaunch(false, success, success.Ip), "Disabled route accepted");
      Check(!RouteManager.CanLaunch(true, changed, success.Ip), "Changed IP accepted");
      Check(!RouteManager.CanLaunch(true, new ProbeResult { Success = false }, success.Ip), "Failed probe accepted");
      Check(!RouteManager.CanLaunch(true, null, success.Ip), "Missing probe accepted");
      Check(!RouteManager.ValidIp("<html>bad</html>") && !RouteManager.ValidIp("192.0.2.10\nextra"), "Malformed IP accepted");

      using (var stream = File.OpenRead(Path.Combine(root, "Panel.xaml"))) {
        var window = (Window)XamlReader.Load(stream);
        foreach (string name in new[] { "DragArea", "Root", "RootShift", "StageHost", "AgentList", "ExitAnchor", "RightColumn", "HeadlineBlock" })
          Check(window.FindName(name) != null, "Missing UI element " + name);
        Check(window.TryFindResource("AgentRow") != null, "Missing UI resource AgentRow");
      }

      double half = CubicBezierEase.Out.Solve(0.5), early = CubicBezierEase.Out.Solve(0.1);
      Check(CubicBezierEase.Out.Solve(0) == 0 && CubicBezierEase.Out.Solve(1) == 1 && half > 0.8 && early > 0.3 && early < half, "Bezier easing curve wrong");
      var lanes = new FlowStage();
      lanes.Lanes.Add(new StageLane { Id = "a", Accent = Colors.Orange, Running = true, Tunnel = 9, Direct = 2, Y = 40 });
      lanes.State = 1; lanes.TunnelConnections = 9;
      lanes.Warm(3);
      Check(Fmt.Plural(1, "a", "b", "c") == "a" && Fmt.Plural(3, "a", "b", "c") == "b" && Fmt.Plural(12, "a", "b", "c") == "c" && Fmt.Plural(22, "a", "b", "c") == "b", "Russian plural rules wrong");

      string parentProxy = Environment.GetEnvironmentVariable("HTTPS_PROXY");
      var info = ProxyLauncher.BuildStartInfo("app.exe", RouteManager.Proxy);
      foreach (string key in new[] { "HTTP_PROXY", "HTTPS_PROXY", "ALL_PROXY" }) Check(info.EnvironmentVariables[key] == RouteManager.Proxy, "Child proxy mismatch");
      Check(info.EnvironmentVariables["NODE_USE_ENV_PROXY"] == "1" && !info.UseShellExecute && parentProxy == Environment.GetEnvironmentVariable("HTTPS_PROXY"), "Process-scoped proxy failed");
      Check(info.Arguments.Contains("--proxy-server=" + RouteManager.Proxy), "Chromium proxy flag missing");

      var strict = ProxyLauncher.BuildStartInfo("chatgpt-desktop.exe", RouteManager.Proxy, true);
      Check(strict.Arguments.Contains("DnsOverHttpsUpgrade,DohProviderCloudflare") && strict.Arguments.Contains("MAP * ~NOTFOUND") && strict.Arguments.Contains("--disable-quic") && !info.Arguments.Contains("~NOTFOUND"), "ChatGPT DNS isolation");
      var chromeTest = new ChromeSession(Path.Combine(root, "Chrome Test"));
      if (chromeTest.Exe != null) {
        var on = chromeTest.Build(true, true);
        var off = chromeTest.Build(false, false);
        Check(on.Arguments.Contains("--proxy-server=" + RouteManager.Proxy) && on.Arguments.Contains("--restore-last-session") && on.Arguments.Contains(chromeTest.Profile), "Chrome tunnel");
        Check(off.Arguments.Contains("--no-proxy-server") && !off.Arguments.Contains("--proxy-server=") && off.Arguments.Contains(chromeTest.Profile), "Chrome direct");
      }
      var catalog = AgentCatalog.Defaults();
      Check(AgentMonitor.IsAppImage(catalog[1], "ChatGPT.exe") && !AgentMonitor.IsAppImage(catalog[1], "codex.exe") && !AgentMonitor.IsAppImage(catalog[1], "pwsh.exe"), "Restart must exclude helper processes");
      var ids = new HashSet<string>();
      foreach (var spec in catalog) Check(ids.Add(spec.Id) && spec.Fragments.Length > 0, "Catalog entry invalid: " + spec.Id);
      Check(catalog[0].Kind == "claude" && catalog[0].Fragments.Length == 2 && catalog[0].Fragments[0] == RouteManager.DesktopFragment, "Claude must match desktop first, Code second");
      if (File.Exists(Path.Combine(root, AgentCatalog.FileName))) Check(AgentCatalog.Load(root).Count > 0, "agents.json is empty");

      TcpTable.Established();
      TcpTable.ListenerPid(1);
      Check(AgentMonitor.Sample(catalog, new[] { CoreSession.Port }, 0).Agents.Count == catalog.Count, "Monitor lost agents");

      string fake = Path.Combine(root, "test-home");
      if (Directory.Exists(fake)) Directory.Delete(fake, true);
      try {
        string project = Path.Combine(fake, ".claude", "projects", "p");
        Directory.CreateDirectory(project);
        string transcript = Path.Combine(project, "s.jsonl");
        string today = DateTime.Today.AddHours(12).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        string yesterday = DateTime.Today.AddHours(-12).ToUniversalTime().ToString("yyyy-MM-ddTHH:mm:ss.fffZ", CultureInfo.InvariantCulture);
        Func<string, string, long, string> line = delegate(string id, string stamp, long tokens) {
          return "{\"type\":\"assistant\",\"timestamp\":\"" + stamp + "\",\"message\":{\"id\":\"msg_" + id + "\",\"model\":\"claude-opus-5-5\",\"usage\":{\"input_tokens\":1,\"output_tokens\":" + tokens + "}}}\n";
        };
        File.WriteAllText(transcript, line("A", today, 10) + line("A", today, 120) + line("B", today, 30) + line("C", yesterday, 999) + "{\"type\":\"user\",\"timestamp\":\"" + today + "\"}\n");
        var usage = new ClaudeUsage(fake);
        usage.Scan();
        Check(usage.OutputTokens == 150 && usage.Replies == 2 && usage.Model == "claude-opus-5-5", "Claude usage parse failed: " + usage.OutputTokens + "/" + usage.Replies);
        File.AppendAllText(transcript, line("D", today, 5) + "{\"type\":\"assistant\",\"partial");
        usage.Scan();
        Check(usage.OutputTokens == 155 && usage.Replies == 3, "Claude usage incremental scan failed");

        DateTime now = DateTime.Today;
        string sessions = Path.Combine(fake, ".codex", "sessions", now.ToString("yyyy"), now.ToString("MM"), now.ToString("dd"));
        Directory.CreateDirectory(sessions);
        long future = (long)(DateTime.UtcNow.AddHours(2) - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
        long past = future - 86400;
        File.WriteAllText(Path.Combine(sessions, "rollout-test.jsonl"), "{\"type\":\"event_msg\",\"payload\":{\"type\":\"token_count\",\"rate_limits\":{\"primary\":{\"used_percent\":42.5,\"window_minutes\":300,\"resets_at\":" + future + "},\"secondary\":{\"used_percent\":91.0,\"window_minutes\":10080,\"resets_at\":" + past + "},\"plan_type\":\"plus\"}}}\n");
        File.WriteAllText(Path.Combine(fake, ".codex", "config.toml"), "approval = \"never\"\nmodel = \"gpt-test\"\n");
        var limits = CodexLimits.Read(fake);
        Check(limits.Found && Math.Abs(limits.PrimaryPercent - 42.5) < 0.01 && limits.SecondaryPercent == 0 && limits.Plan == "plus" && limits.Model == "gpt-test" && limits.PrimaryResetUtc.HasValue && !limits.SecondaryResetUtc.HasValue, "Codex limits parse failed");
      } finally { if (Directory.Exists(fake)) Directory.Delete(fake, true); }

      var points = Fmt.Spark(new List<double> { 5, 5, 5 }, 10, 120, 34);
      Check(points.Count == 3 && Math.Abs(points[2].X - 120) < 0.01 && points[0].Y == points[2].Y, "Sparkline layout failed");

      string testPath = Path.Combine(root, "test-state.json");
      var original = new Snapshot { Enabled = true, UrlPresent = true, Url = "http://original.invalid:80", ExpectedIp = success.Ip };
      RouteManager.AtomicWrite(testPath, new JavaScriptSerializer().Serialize(original));
      var copy = new RouteManager(testPath);
      copy.Save();
      Check(copy.State.Url == original.Url && copy.State.ExpectedIp == original.ExpectedIp && copy.State.UrlPresent, "Snapshot roundtrip failed");
      File.Delete(testPath);
      string library = Path.Combine(root, "test-library");
      Directory.CreateDirectory(library);
      string configId = Guid.NewGuid().ToString("D");
      string profilePath = Path.Combine(library, configId + ".json");
      string metaPath = Path.Combine(library, "_meta.json");
      var serializer = new JavaScriptSerializer();
      File.WriteAllText(metaPath, serializer.Serialize(new Dictionary<string, object> { { "appliedId", configId }, { "unrelatedMeta", "keep" } }));
      File.WriteAllText(profilePath, "{\"egressProxyUrl\":\"http://old.invalid:80\",\"egressProxyPacUrl\":\"https://old.invalid/proxy.pac\",\"unrelated\":true}");
      var isolated = new RouteManager(testPath, library);
      bool claudeOpen = RouteManager.IsRunning();
      if (!claudeOpen) {
        isolated.Enable();
        Check(isolated.IsConfigured(), "Local configuration was not applied");
        var edited = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(profilePath));
        edited["laterUserEdit"] = 42;
        File.WriteAllText(profilePath, serializer.Serialize(edited));
        isolated.Disable();
        var restored = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(profilePath));
        Check((string)restored["egressProxyUrl"] == "http://old.invalid:80" && (string)restored["egressProxyPacUrl"] == "https://old.invalid/proxy.pac" && restored.ContainsKey("laterUserEdit") && restored.ContainsKey("unrelated"), "Restore lost existing or later settings");
        isolated.Enable();
        edited = serializer.Deserialize<Dictionary<string, object>>(File.ReadAllText(profilePath));
        edited["egressProxyUrl"] = "http://external.invalid:80";
        File.WriteAllText(profilePath, serializer.Serialize(edited));
        bool refused = false;
        try { isolated.Disable(); } catch (InvalidOperationException) { refused = true; }
        Check(refused, "External proxy modification overwritten");
      } else {
        bool refused = false;
        try { isolated.Enable(); } catch (InvalidOperationException) { refused = true; }
        Check(refused, "Enable must refuse while Claude desktop is running");
      }
      foreach (string file in new[] { profilePath, metaPath, testPath }) if (File.Exists(file)) File.Delete(file);
      Directory.Delete(library);
      File.WriteAllText(Path.Combine(root, "test-result.txt"), "PASS " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + ": Panel.xaml names/resources; bezier easing; flow stage simulation; launch/IP guards; strict IPv4; process-scoped proxy flags; agent catalog; process+TCP monitor; Claude Code usage (dedupe, today only, incremental, partial line); Codex limits (reset windows, plan, model); sparkline; atomic state; Claude proxy " + (claudeOpen ? "guard while Claude open" : "apply/restore preserving unrelated edits") + ".");
      return 0;
    }
  }
}
