// Draws text and shapes it through the statically linked libraries, then opens a window (Window.cs); a non-zero exit
// fails the build.
using System.Runtime.InteropServices;
using HarfBuzzSharp;
using SkiaSharp;

// Raster drawing never touches the GPU backend, so without this call the Metal code is not linked at all.
if (OperatingSystem.IsMacOS ())
    CheckMetal ();

using var typeface = SKTypeface.Default;
using var font = new SKFont (typeface, 32);
using var bitmap = new SKBitmap (200, 60);
using (var canvas = new SKCanvas (bitmap))
using (var paint = new SKPaint { Color = SKColors.Black, IsAntialias = true }) {
    canvas.Clear (SKColors.White);
    canvas.DrawText ("Static", 10, 45, font, paint);
}

var ink = bitmap.Pixels.Count (p => p != SKColors.White);
using var png = bitmap.Encode (SKEncodedImageFormat.Png, 100);

using var stream = typeface.OpenStream (out var faceIndex);
var data = new byte[stream.Length];
stream.Read (data, data.Length);
var handle = System.Runtime.InteropServices.GCHandle.Alloc (data, System.Runtime.InteropServices.GCHandleType.Pinned);
using var blob = new Blob (handle.AddrOfPinnedObject (), data.Length, MemoryMode.Duplicate);
handle.Free ();
using var face = new Face (blob, faceIndex);
using var shapingFont = new HarfBuzzSharp.Font (face);
shapingFont.SetFunctionsOpenType ();
using var buffer = new HarfBuzzSharp.Buffer ();
buffer.AddUtf8 ("Static");
buffer.GuessSegmentProperties ();
shapingFont.Shape (buffer);
var glyphs = buffer.GlyphInfos.Count (g => g.Codepoint != 0);

Console.WriteLine ($"ink={ink} png={png.Size} glyphs={glyphs}");
if (ink <= 100 || png.Size <= 100 || glyphs != 6)
    return 1;

return WindowSmoke.Run (vulkan: args.Contains ("vulkan"));

// The call Avalonia's Skia backend makes. A machine without a Metal device still proves that it links.
static void CheckMetal ()
{
    var device = MTLCreateSystemDefaultDevice ();
    if (device == IntPtr.Zero) {
        Console.WriteLine ("metal: linked, but there is no device to run it on");
        return;
    }

    var queue = Send (device, Selector ("newCommandQueue"));
    using var context = GRContext.CreateMetal (new GRMtlBackendContext { DeviceHandle = device, QueueHandle = queue })
        ?? throw new InvalidOperationException ("Unable to create a GRContext from the Metal device.");
    Console.WriteLine ($"metal: context created, backend={context.Backend}");
}

[DllImport ("/System/Library/Frameworks/Metal.framework/Metal")]
static extern IntPtr MTLCreateSystemDefaultDevice ();

[DllImport ("/usr/lib/libobjc.dylib", EntryPoint = "sel_registerName")]
static extern IntPtr Selector (string name);

[DllImport ("/usr/lib/libobjc.dylib", EntryPoint = "objc_msgSend")]
static extern IntPtr Send (IntPtr receiver, IntPtr selector);
