using System;
using System.Collections.Generic;
using System.Drawing;
using System.Drawing.Imaging;
using System.Linq;
using System.Windows.Forms;
using SkiaSharp;

namespace AmxEventsFormPoc.FloorPlan;

// A device as the canvas sees it: where it is (plan coordinates), how it looks.
// An AMX page's button or link symbol, drawn as part of the page and scaled with
// it.  Rect is in plan units (y up: Top is the low edge).  Clicking one with a
// Target switches to that floor.
public sealed class PlotLink
{
    public SKRect Rect { get; init; }
    public string Caption { get; init; } = "";
    public SKColor Fore { get; init; } = SKColors.Black;
    public SKColor Back { get; init; } = SKColors.LightGray;
    public int Style { get; init; }            // AMX APP: 0 caption only, 1/3 filled, 2 standard button
    public string FontName { get; init; } = "Arial";
    public float FontSize { get; init; }       // plan units
    public bool Bold { get; init; }
    public SKImage? Image { get; init; }       // a link symbol's picture
    public long Target { get; init; }          // floor id, 0 for none
    // An AMX control button's actions (code, node, loop, address); null for links.
    public IReadOnlyList<int[]>? Control { get; init; }
}

public sealed class PlotItem
{
    public string Key { get; init; } = "";
    public float X { get; set; }
    public float Y { get; set; }
    public AmxSymbol Symbol { get; set; }
    // AMX's own pictures for the device's symbol, drawn instead of Symbol (AMX
    // imports): its normal picture, and its picture for the current state.
    public SKImage? Image { get; set; }
    public SKImage? StateImage { get; set; }
    // Drawn AMX's way: with no picture for its state, nothing shows while normal.
    public bool AmxStyle { get; set; }
    public DeviceState State { get; set; }
}

// The floor plan view: draws the plan with Skia into an off-screen bitmap and puts
// that on the control, with the devices drawn on top at a fixed pixel size.
//  - mouse wheel zooms at the cursor, left-drag on empty space pans
//  - left-drag on a device moves it (when AllowEdit), a click selects it
//  - devices dragged in from the device list are dropped where the mouse is
//  - DefineArea() turns the next drag into a rubber band (to cut one floor out of
//    a multi-floor drawing)
// Plan coordinates are drawing units, Y up; the screen is Y down.
public sealed class PlanCanvas : Control
{
    public const string DragFormat = "DraxPlanDevice";

    public event Action<string>? DeviceClicked;
    public event Action<string>? DeviceRightClicked;
    public event Action<long>? LinkClicked;
    public event Action<PlotLink>? ControlClicked;

    private List<PlotLink> _links = new();
    public void SetLinks(IEnumerable<PlotLink> links) { _links = links.ToList(); Invalidate(); }
    public event Action? BackgroundClicked;
    public event Action<string, float, float>? DeviceMoved;
    public event Action<string, float, float>? DeviceDropped;
    public event Action<SKRect>? AreaDefined;

    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool AllowEdit { get; set; } = true;
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string? SelectedKey { get => _selected; set { _selected = value; Invalidate(); } }
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public string StatusText { get; set; } = "";

    private SKPicture? _picture;
    private SKRect _content = new(0, 0, 1000, 1000);
    private List<PlotItem> _items = new();

    // View: pixels per drawing unit, and the plan point at the centre of the control.
    private float _scale = 1;
    private float _cx, _cy;

    // The plan drawn at a given view, reused while panning/zooming and redrawn
    // sharply once the view settles: a big drawing takes a moment to draw in full.
    private SKImage? _planCache;
    private (float Scale, float Cx, float Cy, int W, int H) _cacheView;
    private readonly System.Windows.Forms.Timer _settle = new() { Interval = 120 };
    private readonly System.Windows.Forms.Timer _flashTimer = new() { Interval = 500 };
    private readonly System.Windows.Forms.Timer _animTimer = new() { Interval = 15 };
    private bool _flash;
    private string? _selected;

    private Bitmap? _buffer;

    private enum Drag { None, Pan, Device, Area }
    private Drag _drag;
    private Point _down, _last;
    private bool _moved;
    private string? _dragKey;
    private Rectangle _band;
    private bool _areaMode;

    private (float S0, float X0, float Y0, float S1, float X1, float Y1, DateTime Start)? _anim;

    public PlanCanvas()
    {
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.UserPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.ResizeRedraw, true);
        AllowDrop = true;
        BackColor = Theme.PlanSurround.ToDrawingColor(255);
        _settle.Tick += (_, _) => { _settle.Stop(); RenderPlanCache(); Invalidate(); };
        _flashTimer.Tick += (_, _) => { _flash = !_flash; if (_items.Any(i => i.State != DeviceState.Normal)) Invalidate(); };
        _flashTimer.Start();
        _animTimer.Tick += (_, _) => StepAnimation();
    }

    // ------------------------------------------------------------------ public

    // Set before SetPlan: the picture is a PDF or image to flip for dark plans
    // (a DWG is recorded in light ink instead and drawn as it is).
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool FlipPicture { get; set; }

    public void SetPlan(SKPicture? picture, SKRect content)
    {
        _picture?.Dispose();
        _picture = picture;
        _content = content;
        FitToContent();
    }

    public void SetItems(IEnumerable<PlotItem> items)
    {
        _items = items.ToList();
        Invalidate();
    }

    // A fit asked for while the control is hidden or tiny (the page starts hidden)
    // is held until it has a real size, otherwise the plan is fitted into a few pixels.
    private bool _fitPending;

    public void FitToContent()
    {
        if (_content.Width <= 0 || _content.Height <= 0) return;
        if (!Visible || Width < 200 || Height < 150) { _fitPending = true; return; }
        _fitPending = false;
        _scale = FitScale;
        _cx = _content.MidX;
        _cy = _content.MidY;
        ViewChanged(immediate: true);
    }

    // The scale at which the whole floor fits the window.
    private float FitScale => Math.Min(Width / _content.Width, Height / _content.Height) * 0.95f;

    // Zooming out stops a little beyond the whole floor: further out there's nothing
    // to see but the floor shrinking to a dot.
    private float MinScale => FitScale * 0.6f;

    // Smoothly back to the whole floor (after a reset, or the Fit button).
    public void AnimateFit()
    {
        if (_content.Width <= 0 || _content.Height <= 0 || Width < 200 || Height < 150) { FitToContent(); return; }
        _anim = (_scale, _cx, _cy, FitScale, _content.MidX, _content.MidY, DateTime.Now);
        _animTimer.Start();
    }

    // The + and - buttons: zoom about the centre of the view.
    public void ZoomBy(float factor)
    {
        if (_picture == null) return;
        float target = Math.Max(MinScale, _scale * factor);
        _anim = (_scale, _cx, _cy, target, _cx, _cy, DateTime.Now);
        _animTimer.Start();
    }

    // The part of the plan on screen now, in plan coordinates (Top is the low Y).
    public SKRect VisibleArea
    {
        get
        {
            var a = ScreenToPlan(new Point(0, Height));
            var b = ScreenToPlan(new Point(Width, 0));
            return new SKRect(a.X, a.Y, b.X, b.Y);
        }
    }

    // Smoothly zooms to a point, used when a device goes into alarm. Zooms so roughly
    // a room-sized area is on screen, but never further out than the current view.
    public void ZoomTo(float x, float y)
    {
        float target = Math.Max(_scale, Math.Min(Width, Height) / (Math.Max(_content.Width, _content.Height) / 6f));
        _anim = (_scale, _cx, _cy, target, x, y, DateTime.Now);
        _animTimer.Start();
    }

    public void DefineArea()
    {
        _areaMode = true;
        Cursor = Cursors.Cross;
    }

    public SKPoint ScreenToPlan(Point p) =>
        new((p.X - Width / 2f) / _scale + _cx, -(p.Y - Height / 2f) / _scale + _cy);

    private SKPoint PlanToScreen(float x, float y) =>
        new((x - _cx) * _scale + Width / 2f, -(y - _cy) * _scale + Height / 2f);

    private float SymbolRadius => Math.Max(6f, 9f * DeviceDpi / 96f);

    // ----------------------------------------------------------------- drawing

    protected override void OnPaint(PaintEventArgs e)
    {
        if (Width <= 0 || Height <= 0) return;
        if (_buffer == null || _buffer.Width != Width || _buffer.Height != Height)
        {
            _buffer?.Dispose();
            _buffer = new Bitmap(Width, Height, PixelFormat.Format32bppPArgb);
        }

        var data = _buffer.LockBits(new Rectangle(0, 0, Width, Height), ImageLockMode.WriteOnly, PixelFormat.Format32bppPArgb);
        try
        {
            using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul), data.Scan0, data.Stride);
            Draw(surface.Canvas);
        }
        finally
        {
            _buffer.UnlockBits(data);
        }
        e.Graphics.DrawImageUnscaled(_buffer, 0, 0);
    }

    private void Draw(SKCanvas canvas)
    {
        canvas.Clear(Theme.PlanSurround);

        if (_picture == null)
        {
            using var p = new SKPaint { Color = SKColors.Gray, IsAntialias = true };
            using var f = new SKFont { Size = 16 };
            canvas.DrawText("Open a floor plan to start: Plan > Open floor plan", Width / 2f, Height / 2f, SKTextAlign.Center, f, p);
            return;
        }

        if (_planCache == null || _cacheView.W != Width || _cacheView.H != Height)
            RenderPlanCache();

        // Draw the cached plan, shifted/scaled to the current view if it has moved
        // since it was rendered (a sharp re-render follows when the view settles).
        if (_planCache != null)
        {
            var cv = _cacheView;
            float k = _scale / cv.Scale;
            canvas.Save();
            canvas.Translate(Width / 2f, Height / 2f);
            canvas.Scale(k);
            canvas.Translate((cv.Cx - _cx) * cv.Scale - cv.W / 2f, -(cv.Cy - _cy) * cv.Scale - cv.H / 2f);
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawImage(_planCache, 0, 0, new SKSamplingOptions(SKFilterMode.Linear), paint);
            canvas.Restore();
        }

        foreach (var link in _links) DrawLink(canvas, link);

        float r = SymbolRadius;
        foreach (var item in _items)
        {
            var s = PlanToScreen(item.X, item.Y);
            if (s.X < -40 || s.Y < -40 || s.X > Width + 40 || s.Y > Height + 40) continue;
            // AMX's pictures: in an active state its state picture, alternating with the
            // normal one on the flash, as AMX does; with no state picture, the normal
            // one with a ring in the state colour.
            var picture = item.State != DeviceState.Normal && item.StateImage != null
                ? (_flash || item.Image == null ? item.StateImage : item.Image)
                : item.Image;
            if (picture != null)
            {
                // At its AMX size on the page, scaled with the plan as AMX's pictures are,
                // but never so small it's lost when zoomed right out.
                float size = Math.Max(Math.Max(picture.Width, picture.Height) * _scale, r * 1.6f);
                AmxSymbols.DrawImage(canvas, picture, s.X, s.Y, size, item.State, _flash, item.Key == _selected,
                                     ring: item.StateImage == null);
            }
            // An AMX hotspot or highlight with no normal picture shows nothing until
            // something happens, as in AMX; then the plan's symbol, so it can't be missed.
            else if (item.AmxStyle && item.State == DeviceState.Normal && item.Key != _selected) continue;
            else AmxSymbols.Draw(canvas, item.Symbol, s.X, s.Y, r, item.State, _flash, item.Key == _selected);
        }

        if (_drag == Drag.Area)
        {
            using var band = new SKPaint { Style = SKPaintStyle.Stroke, Color = new SKColor(0x1E, 0x6F, 0xD9), StrokeWidth = 2, PathEffect = SKPathEffect.CreateDash(new[] { 6f, 4f }, 0) };
            canvas.DrawRect(_band.X, _band.Y, _band.Width, _band.Height, band);
        }

        if (!string.IsNullOrEmpty(StatusText))
        {
            using var p = new SKPaint { Color = Theme.PlanCaption, IsAntialias = true };
            using var f = new SKFont { Size = 12 };
            using var back = new SKPaint { Color = Theme.PlanSurround.WithAlpha(230) };
            float w = f.MeasureText(StatusText);
            canvas.DrawRect(0, Height - 24, w + 16, 24, back);
            canvas.DrawText(StatusText, 8, Height - 8, SKTextAlign.Left, f, p);
        }
    }

    private SKRect LinkOnScreen(PlotLink link)
    {
        var a = PlanToScreen(link.Rect.Left, link.Rect.Bottom);   // top left on screen
        var b = PlanToScreen(link.Rect.Right, link.Rect.Top);
        return new SKRect(a.X, a.Y, b.X, b.Y);
    }

    // As AMX draws it: a picture, or a caption on a filled box or standard button, or
    // the caption alone over the page.  Text wraps to the box and is centred.
    private void DrawLink(SKCanvas canvas, PlotLink link)
    {
        var r = LinkOnScreen(link);
        if (r.Right < 0 || r.Bottom < 0 || r.Left > Width || r.Top > Height || r.Width < 2) return;
        if (link.Image != null)
        {
            canvas.DrawImage(link.Image, r, new SKSamplingOptions(SKFilterMode.Linear));
            return;
        }
        if (link.Style != 0)
        {
            using var fill = new SKPaint { Color = link.Back, IsAntialias = true };
            canvas.DrawRect(r, fill);
            if (link.Style == 2)
            {
                using var light = new SKPaint { Color = SKColors.White, StrokeWidth = 1, IsAntialias = false };
                using var dark = new SKPaint { Color = new SKColor(100, 100, 100), StrokeWidth = 1, IsAntialias = false };
                canvas.DrawLine(r.Left, r.Top, r.Right, r.Top, light); canvas.DrawLine(r.Left, r.Top, r.Left, r.Bottom, light);
                canvas.DrawLine(r.Left, r.Bottom, r.Right, r.Bottom, dark); canvas.DrawLine(r.Right, r.Top, r.Right, r.Bottom, dark);
            }
        }
        float size = link.FontSize * _scale;
        if (size < 5 || string.IsNullOrWhiteSpace(link.Caption)) return;
        using var font = new SKFont { Typeface = SKTypeface.FromFamilyName(link.FontName, link.Bold ? SKFontStyle.Bold : SKFontStyle.Normal), Size = size };
        using var ink = new SKPaint { Color = link.Fore, IsAntialias = true };
        var lines = Wrap(link.Caption, font, Math.Max(10, r.Width - 4));
        float lineH = size * 1.15f, y = r.MidY - lineH * lines.Count / 2f + size * 0.85f;
        canvas.Save();
        canvas.ClipRect(r);
        foreach (var l in lines) { canvas.DrawText(l, r.MidX, y, SKTextAlign.Center, font, ink); y += lineH; }
        canvas.Restore();
    }

    private static List<string> Wrap(string text, SKFont font, float width)
    {
        var lines = new List<string>();
        var line = "";
        foreach (var word in text.Split(' ', StringSplitOptions.RemoveEmptyEntries))
        {
            var test = line.Length == 0 ? word : line + " " + word;
            if (line.Length > 0 && font.MeasureText(test) > width) { lines.Add(line); line = word; }
            else line = test;
        }
        if (line.Length > 0) lines.Add(line);
        return lines;
    }

    private PlotLink? HitLink(Point p) =>
        _links.LastOrDefault(l => (l.Target > 0 || l.Control is { Count: > 0 }) && LinkOnScreen(l).Contains(p.X, p.Y));

    private void RenderPlanCache()
    {
        if (_picture == null || Width <= 0 || Height <= 0) return;
        using var surface = SKSurface.Create(new SKImageInfo(Width, Height, SKColorType.Bgra8888, SKAlphaType.Premul));
        var c = surface.Canvas;
        c.Clear(Theme.PlanSurround);
        c.Translate(Width / 2f, Height / 2f);
        c.Scale(_scale, -_scale);
        c.Translate(-_cx, -_cy);
        // White paper, or dark paper with dark plans (View > Theme > Dark plans).
        using (var paper = new SKPaint { Color = Theme.PlanPaper })
            c.DrawRect(_content, paper);
        if (FlipPicture)
        {
            using var flip = Theme.CreatePlanFlip();
            using var paint = new SKPaint { ColorFilter = flip };
            c.DrawPicture(_picture, paint);
        }
        else c.DrawPicture(_picture);
        _planCache?.Dispose();
        _planCache = surface.Snapshot();
        _cacheView = (_scale, _cx, _cy, Width, Height);
    }

    private void ViewChanged(bool immediate = false)
    {
        if (immediate)
        {
            _settle.Stop();
            RenderPlanCache();
        }
        else
        {
            _settle.Stop();
            _settle.Start();
        }
        Invalidate();
    }

    private void StepAnimation()
    {
        if (_anim is not { } a) { _animTimer.Stop(); return; }
        double t = Math.Min(1, (DateTime.Now - a.Start).TotalMilliseconds / 450);
        double ease = 1 - Math.Pow(1 - t, 3);
        // Interpolate zoom in log space so it feels even.
        _scale = (float)Math.Exp(Math.Log(a.S0) + (Math.Log(a.S1) - Math.Log(a.S0)) * ease);
        _cx = (float)(a.X0 + (a.X1 - a.X0) * ease);
        _cy = (float)(a.Y0 + (a.Y1 - a.Y0) * ease);
        if (t >= 1)
        {
            _anim = null;
            _animTimer.Stop();
            ViewChanged(immediate: true);
        }
        else
        {
            Invalidate();
        }
    }

    // ------------------------------------------------------------------- mouse

    private PlotItem? HitDevice(Point p)
    {
        float r = SymbolRadius + 3;
        PlotItem? best = null;
        float bestD = float.MaxValue;
        foreach (var item in _items)
        {
            var s = PlanToScreen(item.X, item.Y);
            float d = (s.X - p.X) * (s.X - p.X) + (s.Y - p.Y) * (s.Y - p.Y);
            if (d <= r * r && d < bestD) { best = item; bestD = d; }
        }
        return best;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        if (!Focused) Focus(); // so the wheel reaches us
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        _anim = null;
        _down = _last = e.Location;
        _moved = false;
        if (e.Button != MouseButtons.Left) return;

        if (_areaMode)
        {
            _drag = Drag.Area;
            _band = new Rectangle(e.Location, Size.Empty);
            return;
        }

        var hit = HitDevice(e.Location);
        if (hit != null)
        {
            _dragKey = hit.Key;
            _drag = AllowEdit ? Drag.Device : Drag.None;
        }
        else
        {
            _dragKey = null;
            _drag = Drag.Pan;
        }
        Capture = true;
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        if (_drag == Drag.None)
        {
            Cursor = _areaMode ? Cursors.Cross : HitDevice(e.Location) != null || HitLink(e.Location) != null ? Cursors.Hand : Cursors.Default;
            return;
        }
        if (Math.Abs(e.X - _down.X) + Math.Abs(e.Y - _down.Y) > 4) _moved = true;

        switch (_drag)
        {
            case Drag.Pan:
                _cx -= (e.X - _last.X) / _scale;
                _cy += (e.Y - _last.Y) / _scale;
                ViewChanged();
                break;
            case Drag.Device when _moved && _dragKey != null:
                var item = _items.FirstOrDefault(i => i.Key == _dragKey);
                if (item != null)
                {
                    var p = ScreenToPlan(e.Location);
                    item.X = p.X;
                    item.Y = p.Y;
                    Invalidate();
                }
                break;
            case Drag.Area:
                _band = Rectangle.FromLTRB(Math.Min(_down.X, e.X), Math.Min(_down.Y, e.Y), Math.Max(_down.X, e.X), Math.Max(_down.Y, e.Y));
                Invalidate();
                break;
        }
        _last = e.Location;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        Capture = false;
        var drag = _drag;
        _drag = Drag.None;

        if (drag == Drag.Area)
        {
            _areaMode = false;
            Cursor = Cursors.Default;
            Invalidate();
            if (_band.Width > 10 && _band.Height > 10)
            {
                var a = ScreenToPlan(new Point(_band.Left, _band.Bottom));
                var b = ScreenToPlan(new Point(_band.Right, _band.Top));
                AreaDefined?.Invoke(new SKRect(a.X, a.Y, b.X, b.Y));
            }
            return;
        }

        // Right-clicking a device opens the Disable / Enable box (AMX uses a double-click,
        // but here a click opens the side panel; Mike, 2026-12-07).
        if (e.Button == MouseButtons.Right)
        {
            if (!_areaMode && Math.Abs(e.X - _down.X) + Math.Abs(e.Y - _down.Y) <= 4 && HitDevice(e.Location) is { } hit)
                DeviceRightClicked?.Invoke(hit.Key);
            return;
        }

        if (!_moved)
        {
            if (_dragKey != null) DeviceClicked?.Invoke(_dragKey);
            else if (e.Button == MouseButtons.Left && HitLink(e.Location) is { } link)
            {
                if (link.Control is { Count: > 0 }) ControlClicked?.Invoke(link);
                else LinkClicked?.Invoke(link.Target);
            }
            else if (e.Button == MouseButtons.Left) BackgroundClicked?.Invoke();
        }
        else if (drag == Drag.Device && _dragKey != null)
        {
            var item = _items.FirstOrDefault(i => i.Key == _dragKey);
            if (item != null) DeviceMoved?.Invoke(item.Key, item.X, item.Y);
        }
        _dragKey = null;
    }

    protected override void OnMouseWheel(MouseEventArgs e)
    {
        base.OnMouseWheel(e);
        _anim = null;
        var before = ScreenToPlan(e.Location);
        _scale = Math.Max(MinScale, _scale * (float)Math.Pow(1.2, e.Delta / 120.0));
        // Keep the point under the cursor where it is.
        var after = ScreenToPlan(e.Location);
        _cx += before.X - after.X;
        _cy += before.Y - after.Y;
        ViewChanged();
    }

    // The size the view was last laid out at, so a resize can tell whether the plan
    // was showing the whole floor at that size.
    private Size _lastSize;

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        var was = _lastSize;
        _lastSize = Size;
        if (_fitPending) { FitToContent(); return; }
        // If the whole floor was showing (nobody had zoomed or panned), fit it again
        // to the new size.  The device list folding away when not logged on as an
        // Administrator widens the plan after the first fit, and without this the
        // floor stayed small in the middle (Mike, 2026-12-07).
        if (_anim is { } a)
        {
            // Mid-way through easing back to the whole floor: aim at the new size's fit.
            if (IsFit(was, a.S1, a.X1, a.Y1) && Width >= 200 && Height >= 150)
                _anim = a with { S1 = FitScale };
        }
        else if (IsFit(was, _scale, _cx, _cy))
        {
            FitToContent();
            return;
        }
        ViewChanged();
    }

    // Whether a view (scale and centre) shows the whole floor at the given size.
    private bool IsFit(Size size, float scale, float cx, float cy)
    {
        if (size.Width < 200 || size.Height < 150 || _content.Width <= 0 || _content.Height <= 0) return false;
        float fit = Math.Min(size.Width / _content.Width, size.Height / _content.Height) * 0.95f;
        float tol = 2f / scale;   // a couple of pixels either way
        return Math.Abs(scale - fit) <= fit * 0.01f
            && Math.Abs(cx - _content.MidX) <= tol
            && Math.Abs(cy - _content.MidY) <= tol;
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (Visible && _fitPending) FitToContent();
    }

    // ------------------------------------------------------------- drag & drop

    protected override void OnDragOver(DragEventArgs e)
    {
        base.OnDragOver(e);
        e.Effect = AllowEdit && _picture != null && e.Data?.GetDataPresent(DragFormat) == true
            ? DragDropEffects.Copy : DragDropEffects.None;
    }

    protected override void OnDragDrop(DragEventArgs e)
    {
        base.OnDragDrop(e);
        if (e.Data?.GetData(DragFormat) is not string key) return;
        var p = ScreenToPlan(PointToClient(new Point(e.X, e.Y)));
        DeviceDropped?.Invoke(key, p.X, p.Y);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _settle.Dispose();
            _flashTimer.Dispose();
            _animTimer.Dispose();
            _planCache?.Dispose();
            _picture?.Dispose();
            _buffer?.Dispose();
        }
        base.Dispose(disposing);
    }
}
