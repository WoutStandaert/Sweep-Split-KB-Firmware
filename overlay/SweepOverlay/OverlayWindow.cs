using System.Collections.Concurrent;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Text;
using static SweepOverlay.Native;

namespace SweepOverlay;

/// <summary>
/// The overlay itself: a borderless, always-on-top, click-through window that
/// never takes focus and has no taskbar button. Drawn into a bitmap and handed
/// to Windows with UpdateLayeredWindow, so the corners are truly see-through.
/// </summary>
sealed class OverlayWindow : NativeWindow
{
    // Same as the configurator: QMK ferris/sweep positions, in key units.
    static readonly (float X, float Y)[] Geom = BuildGeom();
    const int BoardW = 12, BoardH = 5;
    static readonly HashSet<int> Homing = [13, 16]; // F and J: the keys with a nub

    static (float, float)[] BuildGeom()
    {
        float[] colY = [0.93f, 0.31f, 0f, 0.28f, 0.42f];
        var g = new List<(float, float)>();
        for (int r = 0; r < 3; r++)
        {
            for (int c = 0; c < 5; c++) g.Add((c, colY[c] + r));
            for (int c = 0; c < 5; c++) g.Add((7 + c, colY[4 - c] + r));
        }
        g.AddRange([(3.5f, 3.75f), (4.5f, 4f), (6.5f, 4f), (7.5f, 3.75f)]);
        return [.. g];
    }

    static Color Hex(string h) => ColorTranslator.FromHtml(h);
    static readonly Color Bg = Hex("#16171c"), Border = Hex("#2e3039"), KeyFill = Hex("#262830"),
        KeyEdge = Hex("#33363f"), Text = Hex("#eceef3"), Sub = Hex("#8b909c"), Dim = Hex("#565a66"),
        Accent = Hex("#7aa2f7"), Held = Hex("#2a3550"), Hint = Hex("#6b7080"), Down = Hex("#7aa2f7"),
        DownEdge = Hex("#a9c1fb"), DownText = Hex("#11131a"), Home = Hex("#332e22"),
        HomeEdge = Hex("#e0b453"), Nub = Hex("#f2c55c");

    const int Style = WS_EX_LAYERED | WS_EX_TRANSPARENT | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_TOPMOST;

    readonly Options opts;
    readonly Keymap keymap;
    readonly ConcurrentQueue<Action> inbox = new();
    readonly System.Windows.Forms.Timer previewTimer = new() { Interval = 2500 };
    readonly System.Windows.Forms.Timer watchdog = new() { Interval = 1000 };

    int layer;
    IReadOnlySet<int> down = new HashSet<int>();
    bool visible;
    int shownLayer = -1;

    public OverlayWindow(Options opts, Keymap keymap)
    {
        this.opts = opts;
        this.keymap = keymap;
        CreateHandle(new CreateParams
        {
            Caption = "Sweep layer overlay",
            Style = WS_POPUP,
            ExStyle = Style,
        });
        previewTimer.Tick += (_, _) => { previewTimer.Stop(); Show(layer, down, force: true); };
        // Something resetting the extended style would bring back a taskbar
        // button and make the window catch clicks: put it back if so.
        watchdog.Tick += (_, _) =>
        {
            int ex = GetWindowLongW(Handle, GWL_EXSTYLE);
            if ((ex & Style) != Style) SetWindowLongW(Handle, GWL_EXSTYLE, ex | Style);
        };
        watchdog.Start();
    }

    /// <summary>Runs an action on the UI thread. Safe to call from any thread.</summary>
    public void Post(Action a)
    {
        inbox.Enqueue(a);
        PostMessageW(Handle, WM_APP, IntPtr.Zero, IntPtr.Zero);
    }

    protected override void WndProc(ref Message m)
    {
        switch (m.Msg)
        {
            case WM_APP:
                while (inbox.TryDequeue(out var a))
                {
                    try { a(); }
                    catch (Exception e) { Log.Write("overlay: " + e); }
                }
                return;
            case WM_CLOSE: // Alt+F4 or "close" from elsewhere must not end it; quit is in the tray
                return;
            case WM_NCHITTEST:
                m.Result = HTTRANSPARENT;
                return;
            case WM_MOUSEACTIVATE:
                m.Result = MA_NOACTIVATE;
                return;
            case WM_DISPLAYCHANGE or WM_DPICHANGED or WM_SETTINGCHANGE:
                // Screen size, scaling or taskbar moved: lay it out again.
                if (visible) Post(() => Show(shownLayer, down, force: true));
                break;
        }
        base.WndProc(ref m);
    }

    public void SetState(int n, IReadOnlySet<int> keysDown)
    {
        layer = n;
        down = keysDown;
        if (previewTimer.Enabled) return; // a preview is up; it restores the real state when done
        if (n == 0) Hide();
        else Show(n, keysDown);
    }

    public void Preview(int n)
    {
        previewTimer.Stop();
        Show(n, new HashSet<int>(), force: true);
        previewTimer.Start();
    }

    void Hide()
    {
        if (!visible) return;
        ShowWindow(Handle, SW_HIDE);
        visible = false;
        shownLayer = -1;
    }

    void Show(int n, IReadOnlySet<int> keysDown, bool force = false)
    {
        if (n <= 0) { Hide(); return; }
        if (n != shownLayer || !visible || force) keymap.Refresh();
        Render(n, keysDown);
        shownLayer = n;
        visible = true;
    }

    // ------------------------------------------------------------------ drawing
    static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        var p = new GraphicsPath();
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    void Render(int n, IReadOnlySet<int> keysDown)
    {
        var screen = Screen.PrimaryScreen!;
        var wa = screen.WorkingArea;
        var mon = MonitorFromPoint(new POINT { X = wa.Left + wa.Width / 2, Y = wa.Top + wa.Height / 2 }, 1);
        float dpi = GetDpiForMonitor(mon, 0, out uint dx, out _) == 0 ? dx : 96f;
        float s = dpi / 96f * opts.Scale;

        int u = (int)Math.Round(62 * s), pad = (int)Math.Round(18 * s), head = (int)Math.Round(40 * s);
        int w = BoardW * u + 2 * pad, h = BoardH * u + head + pad;
        float pt = dpi / 72f * opts.Scale; // pixels per point
        using var fontMain = new Font("Segoe UI Semibold", 15 * pt, GraphicsUnit.Pixel);
        using var fontSmall = new Font("Segoe UI Semibold", 11 * pt, GraphicsUnit.Pixel);
        using var fontSub = new Font("Segoe UI", 8 * pt, GraphicsUnit.Pixel);
        using var fontTitle = new Font("Segoe UI Semibold", 14 * pt, GraphicsUnit.Pixel);

        using var bmp = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            g.Clear(Color.Transparent);

            using (var path = RoundRect(new RectangleF(0.5f, 0.5f, w - 1, h - 1), 14 * s))
            using (var bgBrush = new SolidBrush(Bg))
            using (var borderPen = new Pen(Border, 1))
            {
                g.FillPath(bgBrush, path);
                g.DrawPath(borderPen, path);
            }

            var names = keymap.Names;
            float titleY = head / 2f + 4 * s;
            var left = new StringFormat { Alignment = StringAlignment.Near, LineAlignment = StringAlignment.Center };
            var right = new StringFormat { Alignment = StringAlignment.Far, LineAlignment = StringAlignment.Center };
            var center = new StringFormat(StringFormatFlags.NoWrap | StringFormatFlags.NoClip)
                { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            using (var b = new SolidBrush(Text)) g.DrawString(keymap.NameOf(n), fontTitle, b, pad, titleY, left);
            using (var b = new SolidBrush(Hint)) g.DrawString($"layer {n}", fontSub, b, w - pad, titleY, right);

            var baseKeys = keymap.Keys(0);
            var keys = keymap.Keys(n);
            float gap = Math.Max(2, (float)Math.Round(4 * s));
            for (int pos = 0; pos < Geom.Length; pos++)
            {
                var (gx, gy) = Geom[pos];
                float x0 = pad + gx * u + gap / 2, y0 = head + gy * u + gap / 2;
                float x1 = x0 + u - gap, y1 = y0 + u - gap;
                bool isDown = keysDown.Contains(pos), homing = Homing.Contains(pos);

                var f = Labels.FaceOf(keys[pos], names);
                Color fill = KeyFill, edge = KeyEdge, color = Text;
                if (f.Kind == "trns")
                {
                    f = Labels.FaceOf(baseKeys[pos], names);
                    color = Dim;
                    if (f.Kind == "layer" && f.Layer == n.ToString())
                    {
                        fill = Held; edge = Accent; color = Accent;
                        f.Sub = "held";
                    }
                }
                else if (f.Kind == "no")
                {
                    fill = Bg; edge = KeyEdge;
                }
                if (homing && (fill == KeyFill || fill == Bg)) { fill = Home; edge = HomeEdge; }
                if (isDown)
                {
                    fill = Down; edge = DownEdge; color = DownText;
                    if (homing) edge = HomeEdge;
                }

                float edgeW = homing ? Math.Max(2, (float)Math.Round(2 * s)) : 1;
                using (var path = RoundRect(new RectangleF(x0, y0, x1 - x0, y1 - y0), 7 * s))
                using (var fb = new SolidBrush(fill))
                using (var ep = new Pen(edge, edgeW))
                {
                    g.FillPath(fb, path);
                    g.DrawPath(ep, path);
                }
                if (homing) // a little bar like the nub on the keycap
                {
                    float nx = (float)Math.Round(8 * s), ny = y1 - (float)Math.Round(4 * s), cx0 = (x0 + x1) / 2;
                    using var np = new Pen(isDown ? DownText : Nub, edgeW) { StartCap = LineCap.Round, EndCap = LineCap.Round };
                    g.DrawLine(np, cx0 - nx, ny, cx0 + nx, ny);
                }
                if (f.Kind == "no" && !isDown) continue;

                float cx = (x0 + x1) / 2, cy = (y0 + y1) / 2;
                var font = f.Main.Length <= 3 ? fontMain : fontSmall;
                using var tb = new SolidBrush(color);
                if (f.Sub.Length > 0)
                {
                    g.DrawString(f.Main, font, tb, cx, cy - 7 * s, center);
                    using var sb = new SolidBrush(color == Accent || color == DownText ? color : Sub);
                    g.DrawString(f.Sub, fontSub, sb, cx, y1 - 10 * s, center);
                }
                else g.DrawString(f.Main, font, tb, cx, cy, center);
            }
        }

        int margin = (int)Math.Round(24 * s);
        int x = wa.Left + (wa.Width - w) / 2;
        int y = opts.Top ? wa.Top + margin : wa.Bottom - h - margin;
        Present(bmp, x, y);
    }

    void Present(Bitmap bmp, int x, int y)
    {
        IntPtr screenDc = GetDC(IntPtr.Zero), memDc = CreateCompatibleDC(screenDc);
        IntPtr hBmp = bmp.GetHbitmap(Color.FromArgb(0)), old = SelectObject(memDc, hBmp);
        try
        {
            var dst = new POINT { X = x, Y = y };
            var size = new SIZE { W = bmp.Width, H = bmp.Height };
            var src = new POINT();
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0, BlendFlags = 0, AlphaFormat = 1, // AC_SRC_ALPHA
                SourceConstantAlpha = (byte)Math.Clamp(opts.Opacity * 255, 0, 255),
            };
            UpdateLayeredWindow(Handle, screenDc, ref dst, ref size, memDc, ref src, 0, ref blend, ULW_ALPHA);
            // Back on top of other topmost windows, without taking focus.
            SetWindowPos(Handle, HWND_TOPMOST, x, y, bmp.Width, bmp.Height, SWP_NOACTIVATE | SWP_SHOWWINDOW);
        }
        finally
        {
            SelectObject(memDc, old);
            DeleteObject(hBmp);
            DeleteDC(memDc);
            ReleaseDC(IntPtr.Zero, screenDc);
        }
    }
}
