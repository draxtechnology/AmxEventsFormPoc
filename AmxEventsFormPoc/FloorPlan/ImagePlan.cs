using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using SkiaSharp;

namespace AmxEventsFormPoc.FloorPlan;

// A floor drawn from a picture: the backgrounds of an imported AMX backup are JPGs.
// Drawn in the picture's own pixels (Y up, like the other plans), so a symbol AMX
// placed at a pixel position lands on the same spot of the picture.  Not offered by
// Open floor plan (DWG and PDF only); floors come from Import AMX backup.
public sealed class ImagePlan : IPlanSource
{
    public static readonly string[] Extensions = { ".jpg", ".jpeg", ".png", ".gif", ".bmp" };

    public static bool Handles(string path) =>
        Array.Exists(Extensions, e => e.Equals(System.IO.Path.GetExtension(path), StringComparison.OrdinalIgnoreCase));

    public string Path { get; }
    public SKRect Extents { get; private set; }
    public double OriginX => 0;
    public double OriginY => 0;
    public IReadOnlyList<PlanLayer> Layers => Array.Empty<PlanLayer>();
    public string Description { get; private set; } = "";

    private SKImage? _image;

    private ImagePlan(string path) => Path = path;

    // Longest side kept in memory: 6,000 px is about 144 MB.
    private const int MaxSide = 6000;

    public static ImagePlan Load(string path)
    {
        var sw = Stopwatch.StartNew();
        var plan = new ImagePlan(path);
        // Read into memory rather than mapping the file: a mapped file stays locked for
        // as long as the picture is held, and an AMX import writing the same picture
        // again (after Plan > Remove all floors) then fails.
        using var data = SKData.CreateCopy(File.ReadAllBytes(path)) ?? throw new IOException("Could not open " + path);
        using var codec = SKCodec.Create(data) ?? throw new InvalidDataException("Not a picture Skia can read: " + System.IO.Path.GetFileName(path));
        var size = codec.Info;
        // A very large picture is decoded smaller (a 20,000 px scan would need well over
        // a gigabyte).  Extents stay the full size, so device positions don't change:
        // Record draws the smaller picture over the same area.
        float scale = Math.Min(1f, (float)MaxSide / Math.Max(size.Width, size.Height));
        if (scale < 1f)
        {
            var dims = codec.GetScaledDimensions(scale);
            using var bitmap = SKBitmap.Decode(codec, size.WithSize(dims.Width, dims.Height))
                               ?? throw new InvalidDataException("Could not read " + System.IO.Path.GetFileName(path));
            plan._image = SKImage.FromBitmap(bitmap);
        }
        else
        {
            plan._image = SKImage.FromEncodedData(data) ?? throw new InvalidDataException("Not a picture Skia can read: " + System.IO.Path.GetFileName(path));
        }
        plan.Extents = new SKRect(0, 0, size.Width, size.Height);
        plan.Description = $"picture {size.Width:N0} x {size.Height:N0} px" + (scale < 1f ? $" (shown at {plan._image.Width:N0} x {plan._image.Height:N0})" : "") +
                           $", read in {sw.Elapsed.TotalSeconds:F1} s";
        return plan;
    }

    public SKPicture Record(ISet<string> hiddenLayers, SKRect? crop, SKColor ink)
    {
        var bounds = crop ?? Extents;
        using var recorder = new SKPictureRecorder();
        var canvas = recorder.BeginRecording(bounds);
        if (crop.HasValue) canvas.ClipRect(crop.Value);
        if (_image != null)
        {
            // Plan Y is up and the view flips it, so the picture goes in flipped.
            canvas.Save();
            canvas.Translate(0, Extents.Height);
            canvas.Scale(1, -1);
            canvas.DrawImage(_image, Extents, new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            canvas.Restore();
        }
        return recorder.EndRecording();
    }

    public List<SKRect> FindFloorAreas() => new() { Extents };

    public void Dispose()
    {
        _image?.Dispose();
        _image = null;
    }
}
