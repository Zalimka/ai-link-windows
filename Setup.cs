using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Diagnostics;
using System.Reflection;
using System.Security.Cryptography;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using System.Web;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Markup;
using System.Windows.Media;
using Map = System.Collections.Generic.Dictionary<string, object>;

namespace ClaudeLink {
  public static class Setup {
    static readonly JavaScriptSerializer Json = new JavaScriptSerializer();
    static readonly string Root = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AI Link", "Windows");
    static readonly string Target = Path.Combine(Root, "AI Link.exe");
    static Stream Resource(string name) { return Assembly.GetExecutingAssembly().GetManifestResourceStream(name); }
    static void Extract(string name, string path) {
      using (var input = Resource(name))
      using (var output = File.Create(path)) input.CopyTo(output);
    }
    static void Require(bool ok, string error) { if (!ok) throw new InvalidOperationException(error); }
    static string Local(int index, string text) {
      int port;
      Require(Int32.TryParse(text, out port) && port > 0 && port <= 65535 && port != 17891 && port != 17892,
        "Укажите порт прокси от 1 до 65535, кроме 17891 и 17892.");
      return Json.Serialize(new { protocol = index == 0 ? "http" : "socks", settings = new { servers = new[] { new { address = "127.0.0.1", port } } } });
    }
    static string Vless(string text) {
      Uri uri;
      Guid id;
      Require(Uri.TryCreate(text.Trim(), UriKind.Absolute, out uri) && uri.Scheme == "vless" && uri.Port > 0 && uri.Host.Length > 0,
        "Нужна одна ссылка vless:// с сервером и портом. Для подписки используйте прокси вашего VPN-клиента.");
      Require(Guid.TryParse(uri.UserInfo, out id), "Проверьте UUID в ссылке VLESS.");
      var q = HttpUtility.ParseQueryString(uri.Query);
      string mode = q["security"], transport = q["type"] ?? "tcp", flow = q["flow"] ?? "";
      Require(mode == "tls" || mode == "reality", "Поддерживаются TLS и Reality. Для других типов используйте локальный прокси.");
      Require((q["encryption"] ?? "none") == "none" && (flow == "" || flow == "xtls-rprx-vision") &&
        (q["headerType"] ?? "none") == "none", "Нестандартные параметры VLESS. Используйте локальный прокси.");
      Require(transport == "tcp" || transport == "raw" || transport == "ws" || transport == "grpc",
        "Поддерживаются TCP, WebSocket и gRPC. Для остальных транспортов выберите локальный прокси.");
      var stream = new Map();
      stream["network"] = transport;
      stream["security"] = mode;
      string sni = q["sni"] ?? q["host"] ?? uri.DnsSafeHost;
      if (mode == "reality") {
        Require(!String.IsNullOrWhiteSpace(q["pbk"]), "В ссылке Reality нет публичного ключа pbk.");
        stream["realitySettings"] = new { serverName = sni, fingerprint = q["fp"] ?? "chrome", publicKey = q["pbk"], shortId = q["sid"] ?? "", spiderX = q["spx"] ?? "/" };
      } else {
        stream["tlsSettings"] = new { serverName = sni, fingerprint = q["fp"] ?? "", alpn = String.IsNullOrEmpty(q["alpn"]) ? null : q["alpn"].Split(',') };
      }
      if (transport == "ws") stream["wsSettings"] = new { path = q["path"] ?? "/", host = q["host"] ?? sni };
      if (transport == "grpc") stream["grpcSettings"] = new { serviceName = q["serviceName"] ?? "", multiMode = q["mode"] == "multi", authority = q["authority"] ?? "" };
      var user = new { id = id.ToString(), encryption = "none", flow };
      return Json.Serialize(new { protocol = "vless", settings = new { vnext = new[] { new { address = uri.DnsSafeHost, port = uri.Port, users = new[] { user } } } }, streamSettings = stream });
    }
    static readonly string[] Files = { "AI Link.exe", "Panel.xaml", @"engine\xray.exe", @"engine\LICENSE", "connection.dat", "state.json" };
    static void WaitForRelease(string path) {
      if (!File.Exists(path)) return;
      for (int i = 0; i < 40; i++) {
        try {
          using (File.Open(path, FileMode.Open, FileAccess.ReadWrite, FileShare.None)) return;
        } catch (IOException) { Thread.Sleep(75); }
      }
      throw new InvalidOperationException("Windows ещё использует Xray. Закройте AI Link и повторите установку.");
    }
    static void Stage(string dir, string config) {
      WaitForRelease(Path.Combine(dir, Files[2]));
      Directory.CreateDirectory(Path.Combine(dir, "engine"));
      Extract("engine", Path.Combine(dir, "engine", "xray.exe"));
      Extract("license", Path.Combine(dir, "engine", "LICENSE"));
      Extract("app", Path.Combine(dir, "AI Link.exe"));
      Extract("panel", Path.Combine(dir, "Panel.xaml"));
      var data = Encoding.UTF8.GetBytes(config);
      try { File.WriteAllBytes(Path.Combine(dir, "connection.dat"), ProtectedData.Protect(data, null, DataProtectionScope.CurrentUser)); }
      finally { Array.Clear(data, 0, data.Length); }
    }
    static void Cleanup(string dir) {
      try {
        if (!Directory.Exists(dir)) return;
        foreach (var f in Files) {
          File.Delete(Path.Combine(dir, f));
          File.Delete(Path.Combine(dir, f + ".old"));
        }
        Directory.Delete(Path.Combine(dir, "engine"));
        Directory.Delete(dir);
      } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
    static async Task<string> Verify(string dir, int port, int second) {
      using (var core = new CoreSession(dir, port, new[] { second })) {
        await core.Start();
        using (var handler = new HttpClientHandler { Proxy = new WebProxy("http://127.0.0.1:" + port), UseProxy = true, AllowAutoRedirect = false })
        using (var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8), MaxResponseContentBufferSize = 512 }) {
          foreach (var endpoint in new[] { "https://api.ipify.org", "https://checkip.amazonaws.com" }) {
            try {
              var ip = (await client.GetStringAsync(endpoint)).Trim();
              IPAddress parsed;
              if (core.Running && IPAddress.TryParse(ip, out parsed) && parsed.AddressFamily == AddressFamily.InterNetwork && parsed.ToString() == ip) return ip;
            } catch (HttpRequestException) { } catch (TaskCanceledException) { }
          }
        }
      }
      throw new InvalidOperationException("Нет ответа через VPN. Проверьте ссылку или тип и порт локального прокси. VPN-клиент должен работать.");
    }
    static void Install(string dir, string root, string ip) {
      WaitForRelease(Path.Combine(dir, Files[2]));
      WaitForRelease(Path.Combine(root, Files[2]));
      Directory.CreateDirectory(Path.Combine(root, "engine"));
      string state = Path.Combine(root, "state.json");
      var previous = File.Exists(state) ? Json.Deserialize<Map>(File.ReadAllText(state)) : new Map();
      previous["ExpectedIp"] = ip;
      File.WriteAllText(Path.Combine(dir, "state.json"), Json.Serialize(previous));
      var committed = new System.Collections.Generic.List<string>();
      try {
        foreach (var f in Files) {
          string dest = Path.Combine(root, f), source = Path.Combine(dir, f);
          if (File.Exists(dest)) File.Replace(source, dest, source + ".old");
          else File.Move(source, dest);
          committed.Add(f);
        }
      } catch {
        foreach (var f in committed) {
          string old = Path.Combine(dir, f) + ".old", dest = Path.Combine(root, f);
          if (File.Exists(old)) File.Replace(old, dest, null); else File.Delete(dest);
        }
        throw;
      }
    }
    static void Shortcut() {
      dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell"));
      string desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
      foreach (string name in new[] { "AI Link.lnk", "AI Link Windows.lnk" }) {
        string link = Path.Combine(desktop, name);
        dynamic item = shell.CreateShortcut(link);
        if (File.Exists(link) && !String.Equals((string)item.TargetPath, Target, StringComparison.OrdinalIgnoreCase)) continue;
        item.TargetPath = Target;
        item.Arguments = "";
        item.WorkingDirectory = Root;
        item.Save();
        return;
      }
      throw new IOException();
    }
    static Window Wizard() {
      Window window;
      using (var stream = Resource("wizard")) window = (Window)XamlReader.Load(stream);
      var local = (Button)window.FindName("Local");
      var link = (Button)window.FindName("Link");
      var secret = (PasswordBox)window.FindName("Secret");
      var ports = (Grid)window.FindName("Ports");
      var port = (TextBox)window.FindName("Port");
      var kind = (ComboBox)window.FindName("Kind");
      var guide = (TextBlock)window.FindName("Guide");
      var status = (TextBlock)window.FindName("Status");
      var go = (Button)window.FindName("Go");
      bool proxy = false, busy = false;
      Action<bool> choose = delegate(bool useProxy) {
        proxy = useProxy;
        secret.Visibility = proxy ? Visibility.Collapsed : Visibility.Visible;
        ports.Visibility = proxy ? Visibility.Visible : Visibility.Collapsed;
        link.Background = proxy ? Brushes.Transparent : go.Background;
        local.Background = proxy ? go.Background : Brushes.Transparent;
        guide.Text = proxy ? "Запустите VPN-клиент. Выберите тип прокси и укажите порт из его настроек." : "Вставьте ссылку vless:// от вашего провайдера. Ключи API сюда вводить не нужно.";
        if (proxy) port.Focus(); else secret.Focus();
      };
      choose(false);
      link.Click += delegate { choose(false); };
      local.Click += delegate { choose(true); };
      window.Closing += delegate(object sender, System.ComponentModel.CancelEventArgs e) { e.Cancel = busy; };
      go.Click += async delegate {
        if (busy) return;
        busy = true;
        window.IsEnabled = false;
        string dir = Path.Combine(Root, ".setup-" + Guid.NewGuid().ToString("N"));
        bool done = false;
        try {
          string config = proxy ? Local(kind.SelectedIndex, port.Text) : Vless(secret.Password);
          status.Text = "Проверяю подключение через ваш VPN…";
          await Task.Run(() => Stage(dir, config));
          string ip = await Verify(dir, 17891, 17892);
          window.IsEnabled = true;
          if (MessageBox.Show(window, "Внешний IP через прокси — " + ip + ". Сверьте его с вашим VPN. Установить AI Link и сохранить этот адрес?", "AI Link", MessageBoxButton.YesNo, MessageBoxImage.Question, MessageBoxResult.No) != MessageBoxResult.Yes) {
            status.Text = "Установка отменена. Настройки не изменены.";
            return;
          }
          window.IsEnabled = false;
          Install(dir, Root, ip);
          secret.Clear();
          try { Shortcut(); } catch { MessageBox.Show("Не удалось создать ярлык. Приложение установлено в " + Root); }
          Process.Start(new ProcessStartInfo(Target) { WorkingDirectory = Root, UseShellExecute = false });
          done = true;
        } catch (InvalidOperationException ex) { status.Text = ex.Message; }
        catch (Exception) { status.Text = "Ошибка установки. Закройте AI Link, проверьте параметры подключения и доступ к папке LocalAppData."; }
        finally {
          Cleanup(dir);
          busy = false;
          window.IsEnabled = true;
          if (done) window.Close();
        }
      };
      return window;
    }

    [STAThread]
    public static int Main(string[] args) {
      ServicePointManager.SecurityProtocol = SecurityProtocolType.Tls12;
      if (args.Length != 0) return Test(args);
      using (var mutex = new Mutex(false, @"Local\AILink.Setup")) {
        if (!mutex.WaitOne(0)) return 1;
        try {
          Mutex panel;
          if (Mutex.TryOpenExisting(@"Local\AILink.UserPanel", out panel)) {
            panel.Dispose();
            MessageBox.Show("Завершите AI Link через меню в трее и снова запустите установщик.");
            return 1;
          }
          Wizard().ShowDialog();
          return 0;
        } finally { mutex.ReleaseMutex(); }
      }
    }
    static int FreePort() {
      var listener = new TcpListener(IPAddress.Loopback, 0);
      listener.Start();
      try { return ((IPEndPoint)listener.LocalEndpoint).Port; }
      finally { listener.Stop(); }
    }

    static int Test(string[] args) {
      if (args.Length != 1 || args[0] != "--self-test") return 2;
      var wizard = Wizard();
      foreach (var name in new[] { "Local", "Link", "Local" }) {
        ((Button)wizard.FindName(name)).RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Require(((Grid)wizard.FindName("Ports")).Visibility == (name == "Local" ? Visibility.Visible : Visibility.Collapsed), "Mode");
      }
      wizard.Close();
      string config = Vless("vless://00000000-0000-4000-8000-000000000001@example.org:443?security=tls&type=ws&path=%2Ftest");
      Require(CoreSession.BuildConfig(config).Contains("/test"), "VLESS");
      foreach (string value in new[] { "bad", "0", "65536", "17891", "17892" }) {
        try { Local(0, value); return 3; } catch (InvalidOperationException) { }
      }
      foreach (string value in new[] { "https://example.org", "vless://bad@example.org:443", "vless://00000000-0000-4000-8000-000000000001@example.org:443?security=reality" }) {
        try { Vless(value); return 4; } catch (InvalidOperationException) { }
      }
      string temp = Path.Combine(Path.GetTempPath(), "AI-Link-" + Guid.NewGuid().ToString("N"));
      string dest = temp + "-installed";
      try {
        Stage(temp, config);
        using (var core = new CoreSession(temp, FreePort())) core.Start().GetAwaiter().GetResult();
        foreach (int kind in new[] { 0, 1 }) {
          Stage(temp, Local(kind, "7890"));
          Install(temp, dest, "192.0.2.1");
          using (var core = new CoreSession(dest, FreePort())) core.Start().GetAwaiter().GetResult();
        }
      } finally { Cleanup(temp); Cleanup(dest); }
      return 0;
    }
  }
}
