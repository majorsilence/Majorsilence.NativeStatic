// Opens a real window with the statically linked libraries under Avalonia and draws into it. Raster drawing to a bitmap
// says nothing about the window system, the GPU backend or, on macOS, libAvaloniaNative; this does.
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Platform;
using Avalonia.Rendering.SceneGraph;
using Avalonia.Skia;
using Avalonia.Themes.Simple;
using Avalonia.Threading;
using SkiaSharp;

static class WindowSmoke
{
    // The backend Skia drew the window with, set by the first frame. Null until then.
    public static volatile string? Backend;

    public static int Run (bool vulkan)
    {
        // A window system that never answers must fail the job, not hang it.
        new Thread (() => { Thread.Sleep (TimeSpan.FromSeconds (60)); Console.Error.WriteLine ("window: timed out"); Environment.Exit (2); })
            { IsBackground = true }.Start ();

        var code = AppBuilder.Configure<SmokeApp> ()
            .UsePlatformDetect ()
            // One mode each: with the default list Avalonia falls back to software without saying so.
            .With (new X11PlatformOptions { RenderingMode = vulkan
                ? [X11RenderingMode.Vulkan] : [X11RenderingMode.Glx, X11RenderingMode.Software] })
            // Avalonia 12.2 asks for Vulkan 1.1 by default. SkiaSharp 4's Skia takes the device's version to be available
            // and cannot make a context when that is higher. Keep all three parts: Avalonia mangles a two-part Version.
            .With (new Avalonia.Vulkan.VulkanOptions {
                VulkanInstanceCreationOptions = new Avalonia.Vulkan.VulkanInstanceCreationOptions { VulkanVersion = new Version (1, 4, 0) } })
            .With (new Win32PlatformOptions { RenderingMode = vulkan ? [Win32RenderingMode.Vulkan] : [Win32RenderingMode.AngleEgl] })
            .With (new AvaloniaNativePlatformOptions { RenderingMode = [
                AvaloniaNativeRenderingMode.Metal, AvaloniaNativeRenderingMode.OpenGl, AvaloniaNativeRenderingMode.Software] })
            .StartWithClassicDesktopLifetime ([]);

        Console.WriteLine ($"window: drawn with {Backend ?? "nothing"}");
        if (Backend is null || vulkan && Backend != "Vulkan")
            return 1;
        return OperatingSystem.IsWindows () && Backend == "software" ? 1 : code;
    }
}

sealed class SmokeApp : Application
{
    public override void Initialize () => Styles.Add (new SimpleTheme ());

    public override void OnFrameworkInitializationCompleted ()
    {
        var desktop = (IClassicDesktopStyleApplicationLifetime) ApplicationLifetime!;
        var panel = new StackPanel ();
        panel.Children.Add (new TextBlock { Text = "Static window", FontSize = 24 });
        panel.Children.Add (new Probe { Width = 200, Height = 60 });
        desktop.MainWindow = new Window { Title = "smoke", Width = 320, Height = 200, Content = panel };

        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds (200) };
        timer.Tick += (_, _) => {
            if (WindowSmoke.Backend is null)
                return;
            timer.Stop ();
            desktop.Shutdown ();
        };
        timer.Start ();
        base.OnFrameworkInitializationCompleted ();
    }
}

sealed class Probe : Control
{
    public override void Render (DrawingContext context) => context.Custom (new Draw (new Rect (Bounds.Size)));

    sealed class Draw (Rect bounds) : ICustomDrawOperation
    {
        public Rect Bounds => bounds;
        public bool HitTest (Point p) => false;
        public bool Equals (ICustomDrawOperation? other) => false;
        public void Dispose () { }

        public void Render (ImmediateDrawingContext context)
        {
            var feature = context.TryGetFeature<ISkiaSharpApiLeaseFeature> ()
                ?? throw new InvalidOperationException ("Avalonia is not drawing with Skia.");
            using var lease = feature.Lease ();
            using var paint = new SKPaint { Color = SKColors.SteelBlue, IsAntialias = true };
            lease.SkCanvas.DrawRoundRect (0, 0, (float) bounds.Width, (float) bounds.Height, 8, 8, paint);
            WindowSmoke.Backend = lease.GrContext?.Backend.ToString () ?? "software";
        }
    }
}
