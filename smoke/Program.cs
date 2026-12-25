// Draws text and shapes it through the statically linked libraries; a non-zero exit fails the build.
using System.Runtime.InteropServices;
using HarfBuzzSharp;
using SkiaSharp;

// Raster drawing never touches the GPU backend, so without this call the Metal code is not linked at all.
if (OperatingSystem.IsMacOS ()) {
    CheckMetal ();
    CheckAvaloniaNative ();
}
if (OperatingSystem.IsWindows ())
    CheckAngle ();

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
return ink > 100 && png.Size > 100 && glyphs == 6 ? 0 : 1;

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

// Avalonia's only import from ANGLE is EGL_GetProcAddress; everything else is looked up through it. Initialising a
// Direct3D 11 display on WARP, the software device, runs the renderer on machines that have no GPU.
static unsafe void CheckAngle ()
{
    var getDisplay = (delegate* unmanaged<int, IntPtr, int*, IntPtr>) EGL_GetProcAddress ("eglGetPlatformDisplayEXT");
    var initialize = (delegate* unmanaged<IntPtr, int*, int*, int>) EGL_GetProcAddress ("eglInitialize");
    if (getDisplay == null || initialize == null)
        throw new InvalidOperationException ("ANGLE's entry points could not be found.");

    // EGL_PLATFORM_ANGLE_ANGLE; type D3D11; device type WARP; EGL_NONE.
    var attributes = stackalloc int[] { 0x3203, 0x3208, 0x3209, 0x320B, 0x3038 };
    var display = getDisplay (0x3202, IntPtr.Zero, attributes);
    int major, minor;
    if (display == IntPtr.Zero || initialize (display, &major, &minor) == 0)
        throw new InvalidOperationException ("Unable to initialise ANGLE on Direct3D 11.");
    Console.WriteLine ($"angle: EGL {major}.{minor} on Direct3D 11");
}

[DllImport ("av_libGLESv2.dll", CharSet = CharSet.Ansi)]
static extern IntPtr EGL_GetProcAddress (string name);

// Avalonia's only import from its macOS library. Creating the factory needs no window or main loop.
static void CheckAvaloniaNative ()
{
    if (CreateAvaloniaNative () == IntPtr.Zero)
        throw new InvalidOperationException ("libAvaloniaNative did not create its factory.");
    Console.WriteLine ("avalonia-native: factory created");
}

[DllImport ("libAvaloniaNative")]
static extern IntPtr CreateAvaloniaNative ();
