# Majorsilence.NativeStatic

Static builds of SkiaSharp's and HarfBuzzSharp's native libraries, packaged so a NativeAOT publish links them
into the executable. No `libSkiaSharp` or `libHarfBuzzSharp` file is published beside it.

Background and plan: [Majorsilence.Forms#862](https://github.com/majorsilence/Majorsilence.Forms/issues/862).
The packages do not depend on Majorsilence.Forms; any SkiaSharp application can use them.

## Status

| RID | State |
|---|---|
| linux-x64, linux-arm64 | Built and smoke-tested in CI |
| win-x64, win-arm64 | Built and smoke-tested in CI |
| osx-x64, osx-arm64 | Built and smoke-tested in CI |
| ANGLE (win-x64, win-arm64) | Built and smoke-tested in CI |
| libAvaloniaNative (osx-x64, osx-arm64) | Built and smoke-tested in CI |

There is one package per operating system. An **Avalonia** app also needs ANGLE on Windows and `libAvaloniaNative` on
macOS, which have their own packages.

## Use

```xml
<PropertyGroup>
  <PublishAot>true</PublishAot>
</PropertyGroup>
<ItemGroup>
  <PackageReference Include="Majorsilence.NativeStatic.SkiaSharp.Linux" Version="4.159.0.1" />  <!-- also .macOS, .Win32 -->
  <PackageReference Include="Majorsilence.NativeStatic.HarfBuzzSharp.Linux" Version="15.0.0.1001" />  <!-- also .macOS, .Win32 -->
  <PackageReference Include="Majorsilence.NativeStatic.ANGLE.Win32" Version="2.1.27548.202604191" />  <!-- Avalonia on Windows -->
  <PackageReference Include="Majorsilence.NativeStatic.AvaloniaNative.macOS" Version="12.2.2.1" />  <!-- Avalonia on macOS -->
</ItemGroup>
```

The ANGLE package replaces the `av_libGLESv2.dll` of one `Avalonia.Angle.Windows.Natives` version (2.1.27548.20260419,
which Avalonia 12.2.2 uses), and the build fails if another is referenced.

The referenced `SkiaSharp` version must be exactly the one the archives were built from; the build fails
otherwise. Without `PublishAot` the packages change nothing.

Skia is built with OpenGL everywhere, Vulkan on Linux and Windows, and Metal on macOS. Avalonia uses Vulkan only
when the application asks for it (`X11PlatformOptions.RenderingMode` or `Win32PlatformOptions.RenderingMode`), and
opens the system's Vulkan loader at run time.

With SkiaSharp 4, also ask for a newer Vulkan than Avalonia 12.2's default of 1.1, or its Vulkan mode draws nothing on a
newer device. This is so with or without static linking. List another rendering mode after Vulkan as a fallback.

```csharp
.With (new VulkanOptions {
    VulkanInstanceCreationOptions = new VulkanInstanceCreationOptions { VulkanVersion = new Version (1, 4, 0) } })
```

Give the version all three parts.

The operating system's libraries stay dynamic. On Linux that includes fontconfig and FreeType, and linking needs
their development packages (`libfontconfig1-dev`, `libfreetype-dev`). Archives built on Ubuntu 24.04 set the
oldest glibc the application can run on.

## Licenses

An application that links these libraries has to carry their copyright notices and license texts. Static linking
leaves no library file to remind anyone, and publishing does not copy the texts beside your executable.

Each package has a `THIRD-PARTY-NOTICES.txt` at its root, which restore leaves in
`~/.nuget/packages/<package id>/<version>/`. Ship the one from every package you reference with your application, for
example in its documentation or an "About" screen. The individual license files are under `licenses/`.

- **SkiaSharp packages:** your documentation must say "This software is based in part on the work of the Independent
  JPEG Group."

This is a summary and not legal advice. The license texts are what applies.

## Publish

The workflow pushes to nuget.org with [trusted publishing](https://learn.microsoft.com/nuget/nuget-org/trusted-publishing),
so the repository holds no API key. It needs two things set up once:

- A trusted publishing policy on nuget.org: repository owner `majorsilence`, repository `Majorsilence.NativeStatic`,
  workflow file `build.yml`, no environment.
- A repository variable `NUGET_USER` holding the nuget.org profile name that owns the policy.

Then run **Build static libraries** from `main` with **publish** ticked.

## Build

CI builds every RID. To build one locally, run from the repository root. Linux, in the container that CI uses:

```sh
mkdir -p .native/home
docker build -t nativestatic-linux -f build/Dockerfile.linux build/
docker run --rm --user $(id -u):$(id -g) -e HOME=/work/.native/home -e DOTNET_CLI_HOME=/work/.native/home -v "$PWD":/work -w /work nativestatic-linux \
    sh -c 'dotnet run build/build.cs -- native && dotnet run build/build.cs -- pack && dotnet run build/build.cs -- smoke'
```

Windows needs Visual Studio's C++ tools, LLVM 22 or newer (set `LLVM_HOME` if it is not in `C:\Program Files\LLVM`), Python 3 (also callable as `python3`) and the .NET 10 SDK; macOS
needs Xcode, Python 3 and the .NET 10 SDK. On both, run the three steps directly. A local `pack` holds only the
RIDs built on that machine.

ANGLE is built separately, on an x64 Windows machine with Visual Studio's C++ tools (including the ARM64 ones for
`arm64`): `dotnet run build/build.cs -- angle x64`.

`libAvaloniaNative` is also built separately, on macOS: `dotnet run build/build.cs -- avalonia`. It replaces the dylib
of exactly one Avalonia version (12.2.2), and the build fails if another `Avalonia.Native` is referenced.

`native-lock.json` pins the upstream versions, the `mono/skia` commit and the package versions.

## Credits

The GN arguments follow [Corona-Studio/SkiaSharp.Native](https://github.com/Corona-Studio/SkiaSharp.Native) (MIT).
Skia and its dependencies keep their own licenses, which are packed into each package under `licenses/`.
