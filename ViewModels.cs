using System;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Windows.Input;
using System.Windows.Media;

namespace ClaudeLink {
  public abstract class Observable : INotifyPropertyChanged {
    public event PropertyChangedEventHandler PropertyChanged;
    protected void Set<T>(ref T field, T value, [CallerMemberName] string name = null) {
      if (Equals(field, value)) return;
      field = value;
      var handler = PropertyChanged;
      if (handler != null) handler(this, new PropertyChangedEventArgs(name));
    }
  }

  public sealed class RelayCommand : ICommand {
    readonly Action run;
    readonly Func<bool> can;
    public RelayCommand(Action run, Func<bool> can = null) { this.run = run; this.can = can; }
    public event EventHandler CanExecuteChanged;
    public bool CanExecute(object parameter) { return can == null || can(); }
    public void Execute(object parameter) { if (CanExecute(parameter)) run(); }
    public void Refresh() { var handler = CanExecuteChanged; if (handler != null) handler(this, EventArgs.Empty); }
  }

  public static class Palette {
    public static readonly SolidColorBrush Ok = Make("#4CC38A");
    public static readonly SolidColorBrush Warn = Make("#D9A441");
    public static readonly SolidColorBrush Bad = Make("#FFAA70");
    public static readonly SolidColorBrush Info = Make("#3EB8C8");
    public static readonly SolidColorBrush Text = Make("#EEF0F5");
    public static readonly SolidColorBrush Muted = Make("#7A8296");
    public static readonly SolidColorBrush Dim = Make("#9CAFC6");

    public static SolidColorBrush Make(string hex) {
      var brush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(hex));
      brush.Freeze();
      return brush;
    }
  }

  public sealed class EventLine {
    public string Time { get; set; }
    public string Text { get; set; }
    public Brush Tone { get; set; }
  }

  public sealed class AgentView : Observable {
    public readonly AgentSpec Spec;
    public AgentView(AgentSpec spec) {
      Spec = spec;
      Accent = Palette.Make(spec.Accent);
      try {
        if (spec.Kind == "chatgpt" || spec.Kind == "claude") {
          string file = System.IO.Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "icons", spec.Kind + ".png");
          if (System.IO.File.Exists(file)) Icon = new System.Windows.Media.Imaging.BitmapImage(new Uri(file));
        } else if (spec.Installed) {
          using (var icon = System.Drawing.Icon.ExtractAssociatedIcon(spec.ExePath))
            if (icon != null) Icon = System.Windows.Interop.Imaging.CreateBitmapSourceFromHIcon(icon.Handle, System.Windows.Int32Rect.Empty, System.Windows.Media.Imaging.BitmapSizeOptions.FromEmptyOptions());
        }
      } catch (Exception) { Icon = null; }
    }
    public string Name { get { return Spec.Name; } }
    public ImageSource Icon { get; private set; }
    public string Mark { get { return Spec.Mark; } }
    public SolidColorBrush Accent { get; private set; }
    public RelayCommand LaunchCommand { get; set; }
    public RelayCommand RestartCommand { get; set; }
    public RelayCommand StopCommand { get; set; }

    bool installed, running, hasDirect;
    public bool HasDirect { get { return hasDirect; } set { Set(ref hasDirect, value); } }
    double cardOpacity = 1;
    string statsText = "", routeText = "…", line1 = "", line2 = "";
    Brush routeBrush = Palette.Dim;

    public bool Installed { get { return installed; } set { Set(ref installed, value); } }
    public bool Running { get { return running; } set { Set(ref running, value); } }
    public double CardOpacity { get { return cardOpacity; } set { Set(ref cardOpacity, value); } }
    public string StatsText { get { return statsText; } set { Set(ref statsText, value); } }
    public string RouteText { get { return routeText; } set { Set(ref routeText, value); } }
    public Brush RouteBrush { get { return routeBrush; } set { Set(ref routeBrush, value); } }
    public string Line1 { get { return line1; } set { Set(ref line1, value); } }
    public string Line2 { get { return line2; } set { Set(ref line2, value); } }
  }

  public sealed class PanelView : Observable {
    public readonly ObservableCollection<AgentView> Agents = new ObservableCollection<AgentView>();
    public readonly ObservableCollection<EventLine> Events = new ObservableCollection<EventLine>();
    public ObservableCollection<AgentView> AgentList { get { return Agents; } }
    public ObservableCollection<EventLine> EventList { get { return Events; } }

    public RelayCommand ConnectCommand { get; set; }
    public RelayCommand DisconnectCommand { get; set; }
    public RelayCommand CheckCommand { get; set; }
    public RelayCommand LogCommand { get; set; }
    public RelayCommand AcceptCommand { get; set; }
    public RelayCommand RestoreCommand { get; set; }
    public RelayCommand MinimizeCommand { get; set; }
    public RelayCommand HideCommand { get; set; }

    string modeTag = "", clock = "", connectLabel = "Подключить", headline = "Проверяю туннель", detail = "Собираю данные о нейросетях и маршруте";
    string kpiFound = "", kpiRunning = "0", kpiConn = "0", kpiDirect = "0";
    string ip = "—", ipPill = "проверка", latency = "—", latencySub = "Ждёт первой проверки";
    string uptime = "—", server = "—", adapter = "—", ports = "17891 · 17892";
    Brush headlineBrush = Palette.Muted, kpiDirectBrush = Palette.Muted, ipPillBrush = Palette.Muted;
    PointCollection latencyPoints = new PointCollection();

    public string ModeTag { get { return modeTag; } set { Set(ref modeTag, value); } }
    public string Clock { get { return clock; } set { Set(ref clock, value); } }
    public string ConnectLabel { get { return connectLabel; } set { Set(ref connectLabel, value); } }
    public string Headline { get { return headline; } set { Set(ref headline, value); } }
    public Brush HeadlineBrush { get { return headlineBrush; } set { Set(ref headlineBrush, value); } }
    public string Detail { get { return detail; } set { Set(ref detail, value); } }
    public string KpiFound { get { return kpiFound; } set { Set(ref kpiFound, value); } }
    public string KpiRunning { get { return kpiRunning; } set { Set(ref kpiRunning, value); } }
    public string KpiConn { get { return kpiConn; } set { Set(ref kpiConn, value); } }
    public string KpiDirect { get { return kpiDirect; } set { Set(ref kpiDirect, value); } }
    public Brush KpiDirectBrush { get { return kpiDirectBrush; } set { Set(ref kpiDirectBrush, value); } }
    public string Ip { get { return ip; } set { Set(ref ip, value); } }
    public string IpPill { get { return ipPill; } set { Set(ref ipPill, value); } }
    public Brush IpPillBrush { get { return ipPillBrush; } set { Set(ref ipPillBrush, value); } }
    public string Latency { get { return latency; } set { Set(ref latency, value); } }
    public string LatencySub { get { return latencySub; } set { Set(ref latencySub, value); } }
    public PointCollection LatencyPoints { get { return latencyPoints; } set { Set(ref latencyPoints, value); } }
    public string Uptime { get { return uptime; } set { Set(ref uptime, value); } }
    public string Server { get { return server; } set { Set(ref server, value); } }
    public string Adapter { get { return adapter; } set { Set(ref adapter, value); } }
    public string Ports { get { return ports; } set { Set(ref ports, value); } }
  }
}
