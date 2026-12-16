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

        // The panel is drawn onto an opaque image, so the text can use ClearType
        // (Windows only does subpixel text on an opaque background). The rounded
        // outline is drawn separately as a mask and becomes the alpha channel.
        using var scene = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppRgb);
        using var mask = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        float outerR = 14 * s;
        using (var g = Graphics.FromImage(mask))
        using (var path = RoundRect(new RectangleF(0, 0, w, h), outerR))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.Clear(Color.Transparent);
            g.FillPath(Brushes.White, path);
        }
        using (var g = Graphics.FromImage(scene))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.Half;
            g.Clear(Bg);
            using (var path = RoundRect(new RectangleF(0.5f, 0.5f, w - 1, h - 1), outerR - 0.5f))
            using (var borderPen = new Pen(Border, 1))
                g.DrawPath(borderPen, path);

            var names = keymap.Names;
            int titleY = (int)Math.Round(head / 2f + 4 * s);
            g.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            void DrawText(string text, Font font, Color color, int cx, int cy, TextFormatFlags align)
            {
                using var sf = new StringFormat(StringFormat.GenericTypographic)
                {
                    Alignment = align switch
                    {
                        TextFormatFlags.Left => StringAlignment.Near,
                        TextFormatFlags.Right => StringAlignment.Far,
                        _ => StringAlignment.Center,
                    },
                    LineAlignment = StringAlignment.Center,
                    FormatFlags = StringFormatFlags.NoWrap | StringFormatFlags.NoClip,
                };
                using var brush = new SolidBrush(color);
                g.DrawString(text, font, brush, cx, cy, sf);
            }
            DrawText(keymap.NameOf(n), fontTitle, Text, pad, titleY, TextFormatFlags.Left);
            DrawText($"layer {n}", fontSub, Hint, w - pad, titleY, TextFormatFlags.Right);

            var baseKeys = keymap.Keys(0);
            var keys = keymap.Keys(n);
            float gap = Math.Max(2, (float)Math.Round(4 * s));
            for (int pos = 0; pos < Geom.Length; pos++)
            {
                var (gx, gy) = Geom[pos];
                // Whole pixels, so 1 px edges stay sharp.
                float x0 = MathF.Round(pad + gx * u + gap / 2), y0 = MathF.Round(head + gy * u + gap / 2);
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

                float edgeW = homing ? Math.Max(2, MathF.Round(2 * s)) : 1;
                float inset = edgeW / 2; // keep the stroke inside the key, on the pixel grid
                using (var path = RoundRect(new RectangleF(x0 + inset, y0 + inset, x1 - x0 - edgeW, y1 - y0 - edgeW), 7 * s))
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

                int cx = (int)Math.Round((x0 + x1) / 2), cy = (int)Math.Round((y0 + y1) / 2);
                var font = f.Main.Length <= 3 ? fontMain : fontSmall;
                if (f.Sub.Length > 0)
                {
                    DrawText(f.Main, font, color, cx, cy - (int)Math.Round(7 * s), TextFormatFlags.HorizontalCenter);
                    DrawText(f.Sub, fontSub, color == Accent || color == DownText ? color : Sub,
                             cx, (int)Math.Round(y1 - 10 * s), TextFormatFlags.HorizontalCenter);
                }
                else DrawText(f.Main, font, color, cx, cy, TextFormatFlags.HorizontalCenter);
            }
        }

        using var bmp = Compose(scene, mask);

        int margin = (int)Math.Round(24 * s);
        int x = wa.Left + (wa.Width - w) / 2;
        int y = opts.Top ? wa.Top + margin : wa.Bottom - h - margin;
        Present(bmp, x, y);
    }

    /// <summary>The scene's colours with the mask's alpha, as one ARGB image.</summary>
    static unsafe Bitmap Compose(Bitmap scene, Bitmap mask)
    {
        int w = scene.Width, h = scene.Height;
        var result = new Bitmap(w, h, System.Drawing.Imaging.PixelFormat.Format32bppArgb);
        var rect = new Rectangle(0, 0, w, h);
        var fmt = System.Drawing.Imaging.PixelFormat.Format32bppArgb;
        var sd = scene.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, fmt);
        var md = mask.LockBits(rect, System.Drawing.Imaging.ImageLockMode.ReadOnly, fmt);
        var rd = result.LockBits(rect, System.Drawing.Imaging.ImageLockMode.WriteOnly, fmt);
        try
        {
            for (int y = 0; y < h; y++)
            {
                uint* sp = (uint*)((byte*)sd.Scan0 + y * sd.Stride);
                uint* mp = (uint*)((byte*)md.Scan0 + y * md.Stride);
                uint* rp = (uint*)((byte*)rd.Scan0 + y * rd.Stride);
                for (int x = 0; x < w; x++)
                    rp[x] = (sp[x] & 0x00FFFFFF) | (mp[x] & 0xFF000000);
            }
        }
        finally
        {
            scene.UnlockBits(sd);
            mask.UnlockBits(md);
            result.UnlockBits(rd);
        }
        return result;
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
