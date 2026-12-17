using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace ClaudeLink {
  public sealed class CubicBezierEase : EasingFunctionBase {
    readonly double x1, y1, x2, y2;
    public CubicBezierEase(double x1, double y1, double x2, double y2) { this.x1 = x1; this.y1 = y1; this.x2 = x2; this.y2 = y2; EasingMode = EasingMode.EaseIn; }
    public static readonly CubicBezierEase Out = Frozen(0.22, 1, 0.36, 1);
    static CubicBezierEase Frozen(double a, double b, double c, double d) { var ease = new CubicBezierEase(a, b, c, d); ease.Freeze(); return ease; }
    protected override Freezable CreateInstanceCore() { return new CubicBezierEase(x1, y1, x2, y2); }
    protected override double EaseInCore(double t) { return Solve(t); }
    public double Solve(double x) {
      if (x <= 0) return 0;
      if (x >= 1) return 1;
      double t = x;
      for (int i = 0; i < 8; i++) {
        double error = Curve(t, x1, x2) - x;
        if (Math.Abs(error) < 1e-5) break;
        double slope = Slope(t, x1, x2);
        if (Math.Abs(slope) < 1e-6) break;
        t -= error / slope;
      }
      t = Math.Max(0, Math.Min(1, t));
      return Curve(t, y1, y2);
    }
    static double Curve(double t, double a, double b) { double u = 1 - t; return 3 * u * u * t * a + 3 * u * t * t * b + t * t * t; }
    static double Slope(double t, double a, double b) { double u = 1 - t; return 3 * u * u * a + 6 * u * t * (b - a) + 3 * t * t * (1 - b); }
  }

  public sealed class StageLane {
    public string Id;
    public Color Accent;
    public bool Running;
    public int Tunnel;
    public int Direct;
    public double Y = double.NaN;
    internal double TunnelDebt, DirectDebt, Glow;
  }

  public sealed class FlowStage : FrameworkElement {
    struct Particle { public int Lane, Kind; public double U, Speed; }
    struct Bezier {
      public Point A, B, C, D;
      public Point At(double t) {
        double u = 1 - t, a = u * u * u, b = 3 * u * u * t, c = 3 * u * t * t, d = t * t * t;
        return new Point(a * A.X + b * B.X + c * C.X + d * D.X, a * A.Y + b * B.Y + c * C.Y + d * D.Y);
      }
      public Geometry Geometry() {
        var geometry = new StreamGeometry();
        using (var context = geometry.Open()) { context.BeginFigure(A, false, false); context.BezierTo(B, C, D, true, false); }
        geometry.Freeze();
        return geometry;
      }
    }

    public static readonly Color Accent = Color.FromRgb(0x3E, 0xB8, 0xC8);
    static readonly Color Positive = Color.FromRgb(0x4C, 0xC3, 0x8A);
    static readonly Color Warning = Color.FromRgb(0xD9, 0xA4, 0x41);
    static readonly Color Negative = Color.FromRgb(0xE5, 0x48, 0x4D);
    static readonly Brush Card = Frozen(new SolidColorBrush(Color.FromRgb(0x11, 0x14, 0x1C)));
    static readonly Brush Primary = Frozen(new SolidColorBrush(Color.FromRgb(0xEE, 0xF0, 0xF5)));
    static readonly Brush Muted = Frozen(new SolidColorBrush(Color.FromRgb(0x7A, 0x82, 0x96)));
    static readonly Pen Idle = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x30, 0xEE, 0xF0, 0xF5)), 1) { DashStyle = new DashStyle(new double[] { 2, 4 }, 0) });
    static readonly Pen Active = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x4C, 0xEE, 0xF0, 0xF5)), 1));
    static readonly Pen Hairline = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x24, 0xEE, 0xF0, 0xF5)), 1));
    static readonly Pen Bypass = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0xB0, 0xE5, 0x48, 0x4D)), 1) { DashStyle = new DashStyle(new double[] { 3, 3 }, 0) });
    static readonly Typeface Figures = new Typeface(new FontFamily("Consolas"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);
    static readonly Typeface Caption = new Typeface(new FontFamily("Bahnschrift, Segoe UI"), FontStyles.Normal, FontWeights.Normal, FontStretches.Normal);

    readonly DrawingVisual staticLayer = new DrawingVisual();
    readonly DrawingVisual dynamicLayer = new DrawingVisual();
    readonly VisualCollection layers;
    readonly List<Particle> particles = new List<Particle>(128);
    readonly Random random = new Random();
    readonly Dictionary<Color, Brush> dots = new Dictionary<Color, Brush>();
    readonly Dictionary<Color, Pen> tails = new Dictionary<Color, Pen>();
    readonly Dictionary<Color, Pen> strokes = new Dictionary<Color, Pen>();
    Bezier[] lanePaths = new Bezier[0], bypassPaths = new Bezier[0];
    Geometry[] laneGeometry = new Geometry[0], bypassGeometry = new Geometry[0];
    Bezier exitPath;
    Geometry exitGeometry;
    Point core;
    double radius, layoutKey = double.NaN, staticKey = double.NaN;
    bool hadParticles;

    public readonly List<StageLane> Lanes = new List<StageLane>();
    public string Highlight;
    public double ExitY = double.NaN;
    public int State;
    public int TunnelConnections;
    public bool Motion = true;

    public FlowStage() {
      layers = new VisualCollection(this) { staticLayer, dynamicLayer };
      IsHitTestVisible = false;
    }

    protected override int VisualChildrenCount { get { return layers.Count; } }
    protected override Visual GetVisualChild(int index) { return layers[index]; }

    static T Frozen<T>(T value) where T : Freezable { value.Freeze(); return value; }

    public void Frame(double dt) {
      dt = Math.Max(0, Math.Min(0.05, dt));
      double width = ActualWidth, height = ActualHeight;
      if (width < 50 || height < 50) return;
      foreach (var lane in Lanes) {
        double target = Highlight == lane.Id ? 1 : 0;
        lane.Glow += (target - lane.Glow) * Math.Min(1, dt * 12);
        if (Math.Abs(target - lane.Glow) < 0.01) lane.Glow = target;
      }
      Layout(width, height);
      double key = StaticKey();
      if (key != staticKey) { staticKey = key; RenderStatic(width, height); }
      if (!Motion) return;
      Emit(dt);
      Advance(dt);
      if (particles.Count > 0 || hadParticles) RenderDynamic();
      hadParticles = particles.Count > 0;
    }

    public void Warm(double seconds) {
      for (double t = 0; t < seconds; t += 1 / 60.0) { Emit(1 / 60.0); Advance(1 / 60.0); }
      staticKey = double.NaN;
      Frame(0);
      RenderDynamic();
    }

    double StaticKey() {
      double key = State * 7919 + TunnelConnections * 104729 + layoutKey;
      for (int i = 0; i < Lanes.Count; i++) {
        var lane = Lanes[i];
        key += (i + 1) * ((lane.Running ? 13 : 0) + (lane.Direct > 0 ? 29 : 0) + Math.Round(lane.Glow * 50) * 101);
      }
      return key;
    }

    void Emit(double dt) {
      if (Lanes.Count != lanePaths.Length) return;
      for (int i = 0; i < Lanes.Count; i++) {
        var lane = Lanes[i];
        if (lane.Running && lane.Tunnel > 0 && State != 0) {
          lane.TunnelDebt += (0.3 + 0.45 * Math.Sqrt(lane.Tunnel)) * (1 + lane.Glow) * dt;
          while (lane.TunnelDebt >= 1) { lane.TunnelDebt -= 1; Spawn(i, 0, 0.3, 0.12); }
        }
        if (lane.Direct > 0) {
          lane.DirectDebt += (0.35 + 0.4 * Math.Sqrt(lane.Direct)) * dt;
          while (lane.DirectDebt >= 1) { lane.DirectDebt -= 1; Spawn(i, 1, 0.22, 0.08); }
        }
      }
      if (State == 1 && random.NextDouble() < (0.4 + 0.45 * Math.Sqrt(Math.Max(0, TunnelConnections))) * dt) Spawn(-1, 2, 0.42, 0.16);
    }

    void Spawn(int lane, int kind, double speed, double spread) {
      if (particles.Count < 120) particles.Add(new Particle { Lane = lane, Kind = kind, U = 0, Speed = speed + random.NextDouble() * spread });
    }

    void Advance(double dt) {
      for (int i = particles.Count - 1; i >= 0; i--) {
        var particle = particles[i];
        particle.U += particle.Speed * dt;
        if (particle.U >= 1) { particles.RemoveAt(i); continue; }
        particles[i] = particle;
      }
    }

    void Layout(double width, double height) {
      double key = width * 31 + height * 17 + (Double.IsNaN(ExitY) ? 0 : ExitY * 7) + Lanes.Count;
      for (int i = 0; i < Lanes.Count; i++) key += (Double.IsNaN(Lanes[i].Y) ? 0 : Math.Round(Lanes[i].Y)) * (i + 3) * 13;
      if (key == layoutKey) return;
      layoutKey = key;
      radius = Math.Max(52, Math.Min(72, Math.Min(width, height) * 0.12));
      core = new Point(Math.Round(width * 0.56), Math.Round(height * 0.5));
      double exitY = Double.IsNaN(ExitY) ? core.Y : ExitY;
      lanePaths = new Bezier[Lanes.Count];
      bypassPaths = new Bezier[Lanes.Count];
      laneGeometry = new Geometry[Lanes.Count];
      bypassGeometry = new Geometry[Lanes.Count];
      for (int i = 0; i < Lanes.Count; i++) {
        double y = Double.IsNaN(Lanes[i].Y) ? core.Y : Lanes[i].Y;
        var control = new Point(core.X - radius * 2.4, core.Y + (y - core.Y) * 0.18);
        double dx = control.X - core.X, dy = control.Y - core.Y, length = Math.Sqrt(dx * dx + dy * dy);
        lanePaths[i] = new Bezier { A = new Point(0, y), B = new Point(width * 0.26, y), C = control, D = new Point(core.X + dx / length * radius, core.Y + dy / length * radius) };
        laneGeometry[i] = lanePaths[i].Geometry();
        double side = y < core.Y ? -1 : 1;
        bypassPaths[i] = new Bezier { A = new Point(0, y), B = new Point(width * 0.32, y), C = new Point(core.X + radius * 0.4, core.Y + side * (radius + 64)), D = new Point(width, exitY) };
        bypassGeometry[i] = bypassPaths[i].Geometry();
      }
      exitPath = new Bezier { A = new Point(core.X + radius, core.Y), B = new Point(core.X + radius + (width - core.X) * 0.4, core.Y), C = new Point(width - (width - core.X) * 0.3, exitY), D = new Point(width, exitY) };
      exitGeometry = exitPath.Geometry();
    }

    Brush DotOf(Color color) {
      Brush brush;
      if (!dots.TryGetValue(color, out brush)) dots[color] = brush = Frozen(new SolidColorBrush(color));
      return brush;
    }

    Pen TailOf(Color color) {
      Pen pen;
      if (!tails.TryGetValue(color, out pen)) tails[color] = pen = Frozen(new Pen(new SolidColorBrush(Color.FromArgb(0x59, color.R, color.G, color.B)), 1.6) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round });
      return pen;
    }

    Pen StrokeOf(Color color) {
      Pen pen;
      if (!strokes.TryGetValue(color, out pen)) strokes[color] = pen = Frozen(new Pen(new SolidColorBrush(color), 1.5));
      return pen;
    }

    Color StateColor { get { return State == 1 ? Accent : State == 2 ? Warning : Negative; } }

    void RenderStatic(double width, double height) {
      using (var dc = staticLayer.RenderOpen()) {
        for (int i = 0; i < Lanes.Count && i < laneGeometry.Length; i++) {
          var lane = Lanes[i];
          dc.DrawGeometry(null, lane.Running ? Active : Idle, laneGeometry[i]);
          if (lane.Glow > 0) { dc.PushOpacity(lane.Glow); dc.DrawGeometry(null, StrokeOf(lane.Accent), laneGeometry[i]); dc.Pop(); }
          if (lane.Direct > 0) dc.DrawGeometry(null, Bypass, bypassGeometry[i]);
          dc.DrawEllipse(lane.Running ? DotOf(lane.Accent) : Card, lane.Running ? null : Hairline, lanePaths[i].A, 3.5, 3.5);
        }
        if (exitGeometry != null) {
          dc.DrawGeometry(null, State == 1 ? StrokeOf(Accent) : Hairline, exitGeometry);
          dc.DrawEllipse(State == 1 ? DotOf(Accent) : Card, State == 1 ? null : Hairline, exitPath.D, 3.5, 3.5);
        }
        dc.DrawEllipse(null, Hairline, core, radius + 12, radius + 12);
        dc.DrawEllipse(Card, StrokeOf(StateColor), core, radius, radius);
        var count = new FormattedText(TunnelConnections.ToString(CultureInfo.InvariantCulture), CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Figures, 32, Primary, 1.0);
        var caption = new FormattedText(State == 1 ? "в туннеле" : State == 2 ? "проверка" : "туннель выключен", CultureInfo.InvariantCulture, FlowDirection.LeftToRight, Caption, 12, Muted, 1.0);
        double top = core.Y - (count.Height + caption.Height) / 2;
        dc.DrawText(count, new Point(core.X - count.Width / 2, top));
        dc.DrawText(caption, new Point(core.X - caption.Width / 2, top + count.Height));
      }
    }

    void RenderDynamic() {
      using (var dc = dynamicLayer.RenderOpen()) {
        if (Lanes.Count != lanePaths.Length) return;
        foreach (var particle in particles) {
          Bezier path; Color color; double size = 2.2;
          if (particle.Kind == 2) { path = exitPath; color = Accent; }
          else if (particle.Lane < 0 || particle.Lane >= Lanes.Count) continue;
          else if (particle.Kind == 1) { path = bypassPaths[particle.Lane]; color = Negative; }
          else { path = lanePaths[particle.Lane]; color = Lanes[particle.Lane].Accent; size += Lanes[particle.Lane].Glow * 0.8; }
          var head = path.At(particle.U);
          dc.DrawLine(TailOf(color), path.At(Math.Max(0, particle.U - 0.035)), head);
          dc.DrawEllipse(DotOf(color), null, head, size, size);
        }
      }
    }
  }
}
