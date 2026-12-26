// Builds, packs and smoke-tests the static libraries. Run from the repository root:
//   dotnet run build/build.cs -- native   (hours of disk and CPU: fetches and compiles Skia for this machine's RID)
//   dotnet run build/build.cs -- angle x64|arm64   (Windows only: fetches and compiles ANGLE as a static library)
//   dotnet run build/build.cs -- avalonia (macOS only: compiles libAvaloniaNative as a static library, both architectures)
//   dotnet run build/build.cs -- pack     (packs every artifacts/native/<rid> present into NuGet packages)
//   dotnet run build/build.cs -- smoke    (NativeAOT publishes smoke/ against those packages and runs it)
// The GN arguments follow Corona-Studio/SkiaSharp.Native (MIT).
#:property EnableSourceControlManagerQueries=false
#:property EnableSourceLink=false
#:property PublishAot=false

using System.Diagnostics;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;

var root = Directory.GetCurrentDirectory ();
var lockFile = Path.Combine (root, "native-lock.json");
if (!File.Exists (lockFile))
    throw new InvalidOperationException ("Run from the repository root.");

var pins = JsonDocument.Parse (File.ReadAllText (lockFile)).RootElement;
string Pin (string name) => pins.GetProperty (name).GetString ()!;

var windows = OperatingSystem.IsWindows ();
var mac = OperatingSystem.IsMacOS ();
if (!windows && !mac && !OperatingSystem.IsLinux ())
    throw new PlatformNotSupportedException ("Only Windows, macOS and Linux are built.");

var arch = RuntimeInformation.ProcessArchitecture == Architecture.Arm64 ? "arm64" : "x64";
var rid = $"{(windows ? "win" : mac ? "osx" : "linux")}-{arch}";
var commit = Pin ("skiaCommit");
var source = Path.Combine (root, ".native", "skia-" + commit);
var natives = Path.Combine (root, "artifacts", "native");
var libraries = Path.Combine (natives, rid);
var licenses = Path.Combine (root, "artifacts", "licenses");
var packages = Path.Combine (root, "artifacts", "packages");
var angles = Path.Combine (root, "artifacts", "angle");
var angleLicenses = Path.Combine (root, "artifacts", "angle-licenses");
var avalonias = Path.Combine (root, "artifacts", "avalonia");
var avaloniaLicenses = Path.Combine (root, "artifacts", "avalonia-licenses");
var python = windows ? "python" : "python3";

switch (args.FirstOrDefault ()) {
    case "native": await Native (); break;
    case "angle": Angle (args.ElementAtOrDefault (1) ?? arch); break;
    case "avalonia": AvaloniaNative (); break;
    case "pack": Pack (); break;
    case "smoke": Smoke (); break;
    default: throw new ArgumentException ("Expected one of: native, angle, avalonia, pack, smoke.");
}

async Task Native ()
{
    if (!File.Exists (Path.Combine (source, "BUILD.gn"))) {
        var zip = Path.Combine (root, ".native", $"skia-{commit}.zip");
        Directory.CreateDirectory (Path.GetDirectoryName (zip)!);
        using var http = new HttpClient { Timeout = TimeSpan.FromMinutes (30) };
        await using (var download = await http.GetStreamAsync ($"https://github.com/mono/skia/archive/{commit}.zip"))
        await using (var file = File.Create (zip))
            await download.CopyToAsync (file);
        ZipFile.ExtractToDirectory (zip, Path.Combine (root, ".native"), overwriteFiles: true);
        // ZipFile drops nothing we need, but scripts are run through python, so execute bits do not matter.
    }

    // The pinned GN revision has no windows-arm64 binary; the x64 one runs there under emulation.
    if (windows && arch == "arm64") {
        var fetch = Path.Combine (source, "bin", "fetch-gn");
        var script = File.ReadAllText (fetch);
        const string selection = "'x86_64': 'amd64'}[platform.machine().lower()]";
        if (!script.Contains ("# NativeStatic")) {
            if (!script.Contains (selection))
                throw new InvalidOperationException ("fetch-gn changed; review the Windows arm64 patch.");
            File.WriteAllText (fetch, script.Replace (selection,
                selection + "\n  # NativeStatic\n  if OS == 'windows' and cpu == 'arm64':\n    cpu = 'amd64'"));
        }
    }

    Run (source, python, "tools/git-sync-deps");
    if (windows)
        MakeHarfBuzzNanConstant ();
    Run (source, python, "bin/fetch-ninja");

    var gn = Path.Combine (source, "bin", windows ? "gn.exe" : "gn");
    if (!File.Exists (gn))
        Run (source, python, "bin/fetch-gn");

    var output = Path.Combine (source, "out", rid);
    Directory.CreateDirectory (output);
    File.WriteAllText (Path.Combine (output, "args.gn"), GnArguments ());
    Run (source, gn, "gen", output, $"--script-executable={python}");
    Run (source, Path.Combine (source, "third_party", "ninja", windows ? "ninja.exe" : "ninja"),
        "-C", output, "SkiaSharp", "HarfBuzzSharp");

    var extension = windows ? ".lib" : ".a";
    if (Directory.Exists (libraries))
        Directory.Delete (libraries, recursive: true);
    Directory.CreateDirectory (libraries);
    foreach (var archive in Directory.EnumerateFiles (output, "*" + extension, SearchOption.AllDirectories)) {
        var name = Path.GetFileName (archive);
        if (name is "SkiaSharp.lib" or "HarfBuzzSharp.lib")
            name = "lib" + name;
        File.Copy (archive, Path.Combine (libraries, name));   // Throws on a duplicate name, on purpose.
    }

    foreach (var required in new[] { "libSkiaSharp", "libHarfBuzzSharp" })
        if (!File.Exists (Path.Combine (libraries, required + extension)))
            throw new InvalidOperationException ($"The build did not produce {required}{extension}.");

    CollectLicenses ();
}

// Kept beside the archives, because packing happens on a machine that has no Skia source.
void CollectLicenses ()
{
    foreach (var file in Directory.EnumerateFiles (source, "*", SearchOption.AllDirectories)) {
        var name = Path.GetFileName (file).ToUpperInvariant ();
        // libjpeg-turbo keeps the IJG license, which its LICENSE.md defers to, in README.ijg.
        if (name.StartsWith ("LICENSE") || name.StartsWith ("COPYING") || name.StartsWith ("NOTICE") || name == "README.IJG") {
            var target = Path.Combine (licenses, Path.GetRelativePath (source, file));
            Directory.CreateDirectory (Path.GetDirectoryName (target)!);
            File.Copy (file, target, overwrite: true);
        }
    }
}

// HarfBuzz initialises a constexpr from NAN, which clang rejects with the Windows SDK's definition of that macro
// (seen with SDK 10.0.22621 on win-arm64). The value is only a sentinel read back through isnan.
void MakeHarfBuzzNanConstant ()
{
    var header = Path.Combine (source, "third_party", "externals", "harfbuzz", "src", "hb-ot-layout-common.hh");
    var text = File.ReadAllText (header);
    const string original = "static constexpr float INVALID = NAN;";
    const string patched = "static constexpr float INVALID = __builtin_nanf (\"\");";
    if (text.Contains (patched))
        return;
    if (!text.Contains (original))
        throw new InvalidOperationException ("hb-ot-layout-common.hh changed; review the Windows NAN patch.");
    File.WriteAllText (header, text.Replace (original, patched));
}

string GnArguments ()
{
    var flags = windows
        ? "[\"/MT\", \"/EHsc\", \"/Gy\", \"/Gw\", \"/guard:cf\", \"-D_HAS_AUTO_PTR_ETC=1\", \"-DSKIA_C_DLL\""
        : mac
        ? "[\"-ffunction-sections\", \"-fdata-sections\", \"-DSKIA_C_DLL\", \"-DHAVE_ARC4RANDOM_BUF\""
        : "[\"-fPIC\", \"-ffunction-sections\", \"-fdata-sections\", \"-DSKIA_C_DLL\", \"-DHAVE_SYSCALL_GETRANDOM\", \"-DXML_DEV_URANDOM\"";
    flags += ", \"-DSK_AVOID_SLOW_RASTER_PIPELINE_BLURS\", \"-DSK_ENABLE_LEGACY_SHADERCONTEXT\"]";

    var lines = new List<string> {
        $"target_os=\"{(windows ? "win" : mac ? "mac" : "linux")}\"",
        $"target_cpu=\"{arch}\"",
        "is_official_build=true",
        "is_component_build=false",
        "is_static_skiasharp=true",
        "skia_enable_tools=false",
        "skia_enable_ganesh=true",
        "skia_enable_skottie=true",
        "skia_enable_optimize_size=true",
        "skia_use_gl=true",
        // Beside OpenGL, for Avalonia's Vulkan rendering mode. Not on macOS, where Avalonia offers none. The loader
        // (libvulkan.so.1, vulkan-1.dll) is opened by the application at run time, so nothing extra is linked.
        $"skia_use_vulkan={(mac ? "false" : "true")}",
        "skia_use_direct3d=false",
        "skia_use_harfbuzz=false",
        "skia_use_icu=false",
        "skia_use_partition_alloc=false",
        // No RAW/DNG decoding, as in SkiaSharp's own native builds. It would bring Adobe's DNG SDK and its license terms.
        "skia_use_dng_sdk=false",
        "skia_use_piex=false",
        "skia_use_system_expat=false",
        "skia_use_system_libjpeg_turbo=false",
        "skia_use_system_libpng=false",
        "skia_use_system_libwebp=false",
        "skia_use_system_zlib=false",
        $"extra_cflags={flags}",
        $"extra_cflags_cc={flags}"
    };

    if (windows) {
        var llvm = Environment.GetEnvironmentVariable ("LLVM_HOME") ?? @"C:\Program Files\LLVM";
        if (Directory.Exists (llvm))
            lines.Add ($"clang_win=\"{llvm.Replace ('\\', '/')}\"");
    } else if (mac) {
        lines.Add ("min_macos_version=\"12.0\"");
        lines.Add ("skia_use_metal=true");
    } else {
        lines.Add ("cc=\"clang\"");
        lines.Add ("cxx=\"clang++\"");
        lines.Add ("skia_use_x11=false");
    }

    return string.Join ('\n', lines) + '\n';
}

// The source Avalonia builds av_libGLESv2.dll from, with the same backends (Direct3D 11 only), as a static library.
// Both architectures build on an x64 machine, as Avalonia's do.
void Angle (string targetCpu)
{
    if (!windows)
        throw new PlatformNotSupportedException ("ANGLE is only built for Windows.");
    if (targetCpu is not ("x64" or "arm64"))
        throw new ArgumentException ("Expected x64 or arm64.");

    var work = Path.Combine (root, ".native");
    var depotTools = Path.Combine (work, "depot_tools");
    var angle = Path.Combine (work, "angle");
    Directory.CreateDirectory (work);
    Environment.SetEnvironmentVariable ("DEPOT_TOOLS_WIN_TOOLCHAIN", "0");   // Use the installed Visual Studio.
    Environment.SetEnvironmentVariable ("PATH", depotTools + ";" + Environment.GetEnvironmentVariable ("PATH"));
    // depot_tools are batch files, which only cmd can start.
    void Tool (string directory, params string[] command) => Run (directory, "cmd", ["/d", "/c", .. command]);

    if (!Directory.Exists (depotTools))
        Run (work, "git", "clone", "--depth=1", "https://chromium.googlesource.com/chromium/tools/depot_tools.git", depotTools);
    if (!Directory.Exists (angle)) {
        Run (work, "git", "init", "--object-format=sha1", angle);
        Run (angle, "git", "fetch", "--depth=1", "https://github.com/AvaloniaUI/angle.git", Pin ("angleCommit"));
        Run (angle, "git", "checkout", "--detach", "FETCH_HEAD");
    }
    Tool (angle, "python", "scripts/bootstrap.py");
    Tool (angle, "gclient", "sync", "--no-history", "--shallow");

    // Without complete_static_lib the library would hold only its own objects, and not ANGLE's translator and renderer.
    // Chromium's default is also a thin archive, which names object files on this machine instead of containing them.
    var buildFile = Path.Combine (angle, "BUILD.gn");
    var build = File.ReadAllText (buildFile);
    const string target = "angle_static_library(\"libGLESv2_static\") {";
    const string complete = target + "\n  complete_static_lib = true" +
        "\n  suppressed_configs += [ \"//build/config/compiler:thin_archive\" ]";
    if (!build.Contains (complete)) {
        if (!build.Contains (target))
            throw new InvalidOperationException ("ANGLE's BUILD.gn changed; review the static library patch.");
        File.WriteAllText (buildFile, build.Replace (target, complete));
    }

    var targetRid = "win-" + targetCpu;
    var output = Path.Combine (angle, "out", targetRid);
    Directory.CreateDirectory (output);
    File.WriteAllText (Path.Combine (output, "args.gn"), string.Join ('\n',
        "target_os=\"win\"",
        $"target_cpu=\"{targetCpu}\"",
        "is_debug=false",
        "is_component_build=false",
        "symbol_level=0",
        // NativeAOT links the MSVC runtime, so ANGLE has to use MSVC's C++ library and not Chromium's.
        "use_custom_libcxx=false",
        "dcheck_always_on=false",
        "angle_assert_always_on=false",
        "angle_enable_d3d9=false",
        "angle_enable_gl=false",
        "angle_enable_gl_desktop_backend=false",
        "angle_enable_metal=false",
        "angle_enable_null=false",
        "angle_enable_swiftshader=false",
        "angle_enable_vulkan=false",
        "angle_enable_wgpu=false") + "\n");
    Tool (angle, "gn", "gen", $"out/{targetRid}");
    Tool (angle, "autoninja", "-C", $"out/{targetRid}", "libGLESv2_static");

    var destination = Path.Combine (angles, targetRid);
    Directory.CreateDirectory (destination);
    var library = Path.Combine (output, "obj", "libGLESv2_static.lib");
    var magic = new byte[8];
    using (var stream = File.OpenRead (library))
        stream.ReadExactly (magic);
    if (!magic.AsSpan ().SequenceEqual ("!<arch>\n"u8))
        throw new InvalidOperationException ("libGLESv2_static.lib is not a full archive, so it cannot be linked elsewhere.");
    File.Copy (library, Path.Combine (destination, "libGLESv2_static.lib"), overwrite: true);
    CollectAngleLicenses (angle);
}

// The source tree holds far more than gets linked, so take the licenses of what is in it apart from build tools.
void CollectAngleLicenses (string angle)
{
    var roots = new[] { "src/third_party", "src/common/third_party", "third_party/zlib", "third_party/astc-encoder" };
    var files = Directory.EnumerateFiles (angle, "LICENSE*").ToList ();
    foreach (var directory in roots.Select (r => Path.Combine (angle, r)).Where (Directory.Exists))
        files.AddRange (Directory.EnumerateFiles (directory, "*", SearchOption.AllDirectories).Where (f => {
            var name = Path.GetFileName (f).ToUpperInvariant ();
            return name.StartsWith ("LICENSE") || name.StartsWith ("COPYING") || name.StartsWith ("NOTICE");
        }));
    // Present in the source but in none of the library: licenses of test pictures, ceval (only frame capture includes it)
    // and libXNVCtrl (only the Linux X11 build).
    string[] unused = [ "/Test/Images/", "src/third_party/ceval/", "src/third_party/libXNVCtrl/" ];
    files.RemoveAll (f => unused.Any (u => Path.GetRelativePath (angle, f).Replace ('\\', '/').Contains (u)));
    foreach (var file in files) {
        var copy = Path.Combine (angleLicenses, Path.GetRelativePath (angle, file));
        Directory.CreateDirectory (Path.GetDirectoryName (copy)!);
        File.Copy (file, copy, overwrite: true);
    }
}

// Avalonia's Xcode project, which normally produces libAvalonia.Native.OSX.dylib, told to produce an archive.
void AvaloniaNative ()
{
    if (!mac)
        throw new PlatformNotSupportedException ("libAvaloniaNative is only built on macOS.");

    var clone = Path.Combine (root, ".native", "avalonia-" + Pin ("avaloniaVersion"));
    if (!Directory.Exists (clone)) {
        Directory.CreateDirectory (Path.GetDirectoryName (clone)!);
        Run (root, "git", "clone", "--depth=1", "--branch", Pin ("avaloniaVersion"), "https://github.com/AvaloniaUI/Avalonia.git", clone);
    }
    // A tag can be moved; the commit cannot.
    Run (clone, "git", "diff", "--quiet", Pin ("avaloniaCommit"), "HEAD");
    // Avalonia asks for a newer SDK than the one header generation needs.
    File.Delete (Path.Combine (clone, "global.json"));

    var native = Path.Combine (clone, "native", "Avalonia.Native");
    Run (clone, "dotnet", "build", Path.Combine (native, "Avalonia.Native.macOS.proj"),
        "-t:GenerateMicroComItems", "-p:BuildAvaloniaNativeXcodeProject=false");

    foreach (var (targetRid, targetArch) in new[] { ("osx-x64", "x86_64"), ("osx-arm64", "arm64") }) {
        var build = Path.Combine (root, ".native", "avalonia-build", targetRid);
        Run (root, "xcodebuild", "-quiet",
            "-project", Path.Combine (native, "src", "OSX", "Avalonia.Native.OSX.xcodeproj"),
            "-target", "Avalonia.Native.OSX", "-configuration", "Release", "-arch", targetArch,
            "MACH_O_TYPE=staticlib", "PRODUCT_NAME=AvaloniaNative", "EXECUTABLE_PREFIX=lib", "EXECUTABLE_EXTENSION=a",
            "ONLY_ACTIVE_ARCH=NO", "CODE_SIGNING_ALLOWED=NO", "GCC_GENERATE_DEBUGGING_SYMBOLS=NO",
            "GCC_WARN_INHIBIT_ALL_WARNINGS=YES", "CONFIGURATION_BUILD_DIR=" + build, "OBJROOT=" + Path.Combine (build, "obj"));

        var destination = Path.Combine (avalonias, targetRid);
        Directory.CreateDirectory (destination);
        File.Copy (Path.Combine (build, "libAvaloniaNative.a"), Path.Combine (destination, "libAvaloniaNative.a"), overwrite: true);
    }

    Directory.CreateDirectory (avaloniaLicenses);
    foreach (var file in new[] { "licence.md", "NOTICE.md" })
        File.Copy (Path.Combine (clone, file), Path.Combine (avaloniaLicenses, file), overwrite: true);
}

// One THIRD-PARTY-NOTICES.txt per package, holding the licenses of what is linked from it. licenses/ holds more,
// including files for code that is not built. A missing file fails the pack, so that none is dropped unnoticed.
void WriteNotices ()
{
    const string external = "third_party/externals/";
    Notices ("SkiaSharp", licenses,
        "This software is based in part on the work of the Independent JPEG Group.",
        ("Skia", "LICENSE"),
        ("skcms", "modules/skcms/LICENSE"),
        ("etc1", "third_party/etc1/LICENSE"),
        ("Expat", external + "expat/COPYING"),
        ("libjpeg-turbo", external + "libjpeg-turbo/LICENSE.md"),
        ("libjpeg-turbo: IJG license", external + "libjpeg-turbo/README.ijg"),
        ("libpng", external + "libpng/LICENSE"),
        ("libwebp", external + "libwebp/COPYING"),
        ("zlib", external + "zlib/LICENSE"),
        ("Wuffs", external + "wuffs/LICENSE"),
        // Linked on Linux and Windows only; the one notices file serves every operating system's package.
        ("Vulkan headers", "include/third_party/vulkan/LICENSE"),
        ("Vulkan Memory Allocator", external + "vulkanmemoryallocator/LICENSE.txt"));
    Notices ("HarfBuzzSharp", licenses, "",
        ("HarfBuzz", external + "harfbuzz/COPYING"));

    // ANGLE's licenses are collected from only the directories it links, so all of them belong.
    if (Directory.Exists (angles))
        Notices ("ANGLE", angleLicenses, "", Directory
            .EnumerateFiles (angleLicenses, "*", SearchOption.AllDirectories)
            .Select (f => Path.GetRelativePath (angleLicenses, f).Replace ('\\', '/'))
            .Order (StringComparer.Ordinal)
            .Select (f => (f, f))
            .ToArray ());

    if (Directory.Exists (avalonias)) {
        // Avalonia's notices are mostly about its managed code. Its native library carries some Chromium code.
        var notice = File.ReadAllText (Path.Combine (avaloniaLicenses, "NOTICE.md")).ReplaceLineEndings ("\n");
        var start = notice.IndexOf ("\n# Chromium\n", StringComparison.Ordinal);
        if (start < 0)
            throw new InvalidOperationException ("Avalonia's NOTICE.md changed; review the Chromium notice.");
        var end = notice.IndexOf ("\n# ", start + 1, StringComparison.Ordinal);
        Notices ("AvaloniaNative", avaloniaLicenses, notice[start..(end < 0 ? notice.Length : end)].Trim (),
            ("Avalonia", "licence.md"));
    }
}

void Notices (string package, string licenseRoot, string preface, params (string Title, string File)[] components)
{
    var text = new System.Text.StringBuilder ("THIRD-PARTY NOTICES\n\n" +
        "Ship this file, or its contents, with any application that links this package's libraries.\n");
    if (preface.Length > 0)
        text.Append ('\n').Append (preface).Append ('\n');
    foreach (var (title, file) in components)
        text.Append ('\n').Append ('=', 100).Append ('\n').Append (title).Append ('\n').Append ('=', 100).Append ("\n\n")
            .Append (File.ReadAllText (Path.Combine (licenseRoot, file)).TrimEnd ()).Append ('\n');

    var directory = Path.Combine (root, "artifacts", "notices", package);
    Directory.CreateDirectory (directory);
    File.WriteAllText (Path.Combine (directory, "THIRD-PARTY-NOTICES.txt"), text.ToString ());
}

void Pack ()
{
    var rids = Directory.Exists (natives) ? Directory.GetDirectories (natives).Select (d => Path.GetFileName (d)).Order ().ToList () : [];
    if (rids.Count == 0 || !Directory.Exists (licenses))
        throw new InvalidOperationException ($"Nothing to pack under {natives}; run the native step first.");
    Console.WriteLine ("Packing " + string.Join (", ", rids));
    WriteNotices ();

    // One package per operating system, named as SkiaSharp names its native assets.
    foreach (var (os, prefix) in new[] { ("Linux", "linux"), ("macOS", "osx"), ("Win32", "win") }) {
        if (!rids.Any (r => r.StartsWith (prefix + "-")))
            continue;
        foreach (var (project, version, upstream) in new[] {
            ("SkiaSharp", Pin ("skiaPackageVersion"), Pin ("skiaSharpVersion")),
            ("HarfBuzzSharp", Pin ("harfBuzzPackageVersion"), Pin ("harfBuzzSharpVersion")) })
            Run (root, "dotnet", "pack", $"packaging/{project}.csproj", "-o", packages,
                $"-p:Version={version}", $"-p:UpstreamVersion={upstream}", $"-p:NativeOs={os}", $"-p:RidPrefix={prefix}");
    }

    if (Directory.Exists (angles))
        Run (root, "dotnet", "pack", "packaging/ANGLE.csproj", "-o", packages,
            $"-p:Version={Pin ("anglePackageVersion")}", $"-p:UpstreamVersion={Pin ("angleNativesVersion")}");

    if (Directory.Exists (avalonias))
        Run (root, "dotnet", "pack", "packaging/AvaloniaNative.csproj", "-o", packages,
            $"-p:Version={Pin ("avaloniaNativePackageVersion")}", $"-p:UpstreamVersion={Pin ("avaloniaVersion")}");

    // nuget.org refuses a package over 250 MB; find out here rather than at the push.
    foreach (var package in Directory.GetFiles (packages, "*.nupkg")) {
        var megabytes = new FileInfo (package).Length / (1024 * 1024);
        Console.WriteLine ($"{Path.GetFileName (package)}: {megabytes} MB");
        if (megabytes >= 250)
            throw new InvalidOperationException ($"{Path.GetFileName (package)} is too large for nuget.org; split it by RID.");
    }
}

void Smoke ()
{
    var work = Path.Combine (root, "artifacts", "smoke");
    if (Directory.Exists (work))
        Directory.Delete (work, recursive: true);
    var publish = Path.Combine (work, "publish");

    // A private package folder: a rebuilt package keeps its version, and the global cache would serve the old one.
    Run (root, "dotnet", "publish", "smoke/Smoke.csproj", "-c", "Release", "-r", rid, "-o", publish,
        $"-p:RestorePackagesPath={Path.Combine (work, "restore")}",
        $"-p:SkiaPackageVersion={Pin ("skiaPackageVersion")}",
        $"-p:HarfBuzzPackageVersion={Pin ("harfBuzzPackageVersion")}",
        $"-p:SkiaSharpVersion={Pin ("skiaSharpVersion")}",
        $"-p:AnglePackageVersion={Pin ("anglePackageVersion")}",
        $"-p:AngleNativesVersion={Pin ("angleNativesVersion")}",
        $"-p:AvaloniaNativePackageVersion={Pin ("avaloniaNativePackageVersion")}",
        $"-p:AvaloniaVersion={Pin ("avaloniaVersion")}");

    var stray = Directory.EnumerateFiles (publish)
        .Select (f => Path.GetFileName (f))
        .Where (f => f.Contains ("SkiaSharp.") && !f.EndsWith (".pdb") || f.Contains ("HarfBuzzSharp.") && !f.EndsWith (".pdb")
            || f.StartsWith ("av_libGLESv2.", StringComparison.OrdinalIgnoreCase) && !f.EndsWith (".pdb")
            || f.StartsWith ("libAvaloniaNative.") && !f.EndsWith (".pdb"))
        .ToList ();
    if (stray.Count > 0)
        throw new InvalidOperationException ("Dynamic libraries were published: " + string.Join (", ", stray));

    // The smoke opens a window; Linux CI has no display, so it gets a virtual one.
    if (windows || mac)
        Run (publish, Path.Combine (publish, windows ? "Smoke.exe" : "Smoke"));
    else {
        Run (publish, "xvfb-run", "-a", Path.Combine (publish, "Smoke"));
        // Again with Vulkan, on Mesa's software driver. The Windows runners have no Vulkan driver.
        Run (publish, "xvfb-run", "-a", Path.Combine (publish, "Smoke"), "vulkan");
    }
}

static void Run (string directory, string tool, params string[] arguments)
{
    Console.WriteLine ($"> {tool} {string.Join (' ', arguments)}");
    var info = new ProcessStartInfo (tool) { WorkingDirectory = directory };
    foreach (var argument in arguments)
        info.ArgumentList.Add (argument);
    using var process = Process.Start (info)!;
    process.WaitForExit ();
    if (process.ExitCode != 0)
        throw new InvalidOperationException ($"{tool} exited with {process.ExitCode}.");
}
