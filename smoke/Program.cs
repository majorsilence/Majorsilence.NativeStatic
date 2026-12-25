// Draws text and shapes it through the statically linked libraries; a non-zero exit fails the build.
using HarfBuzzSharp;
using SkiaSharp;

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
