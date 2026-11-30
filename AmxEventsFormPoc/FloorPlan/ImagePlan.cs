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

    public static ImagePlan Load(string path)
    {
        var sw = Stopwatch.StartNew();
        var plan = new ImagePlan(path);
        using var data = SKData.Create(path) ?? throw new IOException("Could not open " + path);
        plan._image = SKImage.FromEncodedData(data) ?? throw new InvalidDataException("Not a picture Skia can read: " + System.IO.Path.GetFileName(path));
        plan.Extents = new SKRect(0, 0, plan._image.Width, plan._image.Height);
        plan.Description = $"picture {plan._image.Width:N0} x {plan._image.Height:N0} px, read in {sw.Elapsed.TotalSeconds:F1} s";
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
