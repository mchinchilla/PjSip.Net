using System.Runtime.InteropServices;
using PjSip.Net.Interop.Generated;

namespace PjSip.Net.Internal;

/// <summary>
/// Checks whether the native PJSIP library is available at runtime.
/// When native binaries are not present (e.g. in unit tests), all
/// native calls are skipped gracefully.
/// </summary>
internal static class NativeAvailability
{
    private static readonly Lazy<bool> _isAvailable = new(Probe);

    public static bool IsAvailable => _isAvailable.Value;

    private static bool Probe()
    {
        try
        {
            var interopAssembly = typeof(Endpoint).Assembly;

            Log($"Assembly.Location='{interopAssembly.Location}'");
            Log($"AppContext.BaseDirectory='{AppContext.BaseDirectory}'");
            Log($"IsMacCatalyst={OperatingSystem.IsMacCatalyst()}, IsIOS={OperatingSystem.IsIOS()}, IsOSX={RuntimeInformation.IsOSPlatform(OSPlatform.OSX)}");

            // Try standard library resolution first (works with NuGet packages + deps.json).
            if (NativeLibrary.TryLoad("pjsua2", interopAssembly, null, out _))
            {
                Log("Loaded via TryLoad('pjsua2', assembly)");
                return true;
            }
            Log("TryLoad('pjsua2', assembly) failed");

            // On mobile/Mac Catalyst, Assembly.Location is often empty and there is
            // no deps.json — try loading the bare library name directly.  The native
            // binary sits next to the managed assemblies in the app bundle.
            string libFileName = GetPlatformLibraryFileName();
            if (NativeLibrary.TryLoad(libFileName, out _))
            {
                Log($"Loaded via TryLoad('{libFileName}')");
                return true;
            }
            Log($"TryLoad('{libFileName}') failed");

            // On iOS/Mac Catalyst, the dylib sits at the root of the .app bundle.
            // AppContext.BaseDirectory may point to a subdirectory, so use the
            // bundle path directly via @executable_path resolution.
            if (OperatingSystem.IsIOS() || OperatingSystem.IsMacCatalyst())
            {
                string bundlePath = GetAppleBundlePath();
                Log($"Apple bundle path='{bundlePath}'");
                if (!string.IsNullOrEmpty(bundlePath))
                {
                    // Device iOS ships the binary as a signed framework (a loose root dylib is
                    // left unsigned by the SDK codesign pass → dlopen fails). Probe it first,
                    // then the legacy loose root dylib. Mirrors NativeLoader's order.
                    string frameworkLibPath = Path.Combine(
                        bundlePath, "Frameworks", "libpjsua2.framework", "libpjsua2");
                    bool frameworkLibExists = File.Exists(frameworkLibPath);
                    Log($"frameworkLibPath='{frameworkLibPath}' exists={frameworkLibExists}");
                    if (NativeLibrary.TryLoad(frameworkLibPath, out _))
                    {
                        Log("Loaded via Frameworks path");
                        return true;
                    }
                    Log("TryLoad(frameworkLibPath) failed");

                    string bundleLibPath = Path.Combine(bundlePath, libFileName);
                    bool bundleLibExists = File.Exists(bundleLibPath);
                    Log($"bundleLibPath='{bundleLibPath}' exists={bundleLibExists}");
                    if (NativeLibrary.TryLoad(bundleLibPath, out _))
                    {
                        Log("Loaded via Apple bundle path");
                        return true;
                    }
                    Log("TryLoad(bundleLibPath) failed");
                }
            }

            // Fallback: probe the runtimes folder next to the Interop assembly.
            string baseDir = Path.GetDirectoryName(interopAssembly.Location)
                ?? AppContext.BaseDirectory;
            Log($"baseDir='{baseDir}'");

            // Try flat path first (library next to assemblies in bundle).
            string flatPath = Path.Combine(baseDir, libFileName);
            bool flatExists = File.Exists(flatPath);
            Log($"flatPath='{flatPath}' exists={flatExists}");
            if (NativeLibrary.TryLoad(flatPath, out _))
            {
                Log("Loaded via flat path");
                return true;
            }
            Log("TryLoad(flatPath) failed");

            // Try runtimes subfolder (desktop NuGet layout).
            string runtimesPath = Path.Combine(baseDir, GetPlatformRuntimesPath());
            bool rtExists = File.Exists(runtimesPath);
            Log($"runtimesPath='{runtimesPath}' exists={rtExists}");
            if (NativeLibrary.TryLoad(runtimesPath, out _))
            {
                Log("Loaded via runtimes path");
                return true;
            }
            Log("All probe attempts failed");
            return false;
        }
        catch (Exception ex)
        {
            Log($"Probe exception: {ex}");
            return false;
        }
    }

    /// <summary>
    /// Gets the main bundle path on Apple platforms (iOS / Mac Catalyst).
    /// Uses reflection to avoid a hard dependency on the Apple bindings.
    /// </summary>
    private static string GetAppleBundlePath()
    {
        try
        {
            // Foundation.NSBundle.MainBundle.BundlePath
            var nsBundleType = Type.GetType("Foundation.NSBundle, Microsoft.iOS")
                ?? Type.GetType("Foundation.NSBundle, Microsoft.MacCatalyst")
                ?? Type.GetType("Foundation.NSBundle, Xamarin.iOS");
            if (nsBundleType is null)
            {
                Log("NSBundle type not found via reflection");
                return string.Empty;
            }

            var mainBundleProp = nsBundleType.GetProperty("MainBundle",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Static);
            var mainBundle = mainBundleProp?.GetValue(null);
            if (mainBundle is null)
            {
                Log("NSBundle.MainBundle returned null");
                return string.Empty;
            }

            var bundlePathProp = nsBundleType.GetProperty("BundlePath",
                System.Reflection.BindingFlags.Public | System.Reflection.BindingFlags.Instance);
            return bundlePathProp?.GetValue(mainBundle) as string ?? string.Empty;
        }
        catch (Exception ex)
        {
            Log($"GetAppleBundlePath exception: {ex.Message}");
            return string.Empty;
        }
    }

    private static void Log(string message)
    {
        string line = $"[NativeAvailability] {message}";
        System.Diagnostics.Debug.WriteLine(line);
        try
        {
            string logDir = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            if (string.IsNullOrEmpty(logDir))
                logDir = AppContext.BaseDirectory;
            string logFile = Path.Combine(logDir, "pjsip_native_probe.log");
            File.AppendAllText(logFile, $"{DateTime.Now:HH:mm:ss.fff} {line}\n");
        }
        catch { /* best effort */ }
    }

    /// <summary>Returns just the native library file name for the current platform.</summary>
    private static string GetPlatformLibraryFileName()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
            return "pjsua2.dll";

        if (OperatingSystem.IsMacCatalyst() || OperatingSystem.IsIOS()
            || RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
            return "libpjsua2.dylib";

        if (OperatingSystem.IsAndroid() || RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return "libpjsua2.so";

        return "pjsua2";
    }

    /// <summary>Returns the runtimes sub-path (desktop NuGet layout).</summary>
    private static string GetPlatformRuntimesPath()
    {
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows))
        {
            // ProcessArchitecture, not OSArchitecture: an x64 process running under
            // emulation on Windows on Arm must load the x64 DLL.
            string rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "win-arm64" : "win-x64";
            return Path.Combine("runtimes", rid, "native", "pjsua2.dll");
        }

        // Mac Catalyst: runs on macOS but uses the iOS TFM — check before OSX.
        if (OperatingSystem.IsMacCatalyst() || RuntimeInformation.IsOSPlatform(OSPlatform.OSX))
        {
            string rid = RuntimeInformation.ProcessArchitecture == Architecture.Arm64
                ? "osx-arm64" : "osx-x64";
            return Path.Combine("runtimes", rid, "native", "libpjsua2.dylib");
        }

        if (OperatingSystem.IsAndroid())
            return Path.Combine("runtimes", "android-arm64", "native", "libpjsua2.so");

        if (OperatingSystem.IsIOS())
            return Path.Combine("runtimes", "ios-arm64", "native", "libpjsua2.dylib");

        if (RuntimeInformation.IsOSPlatform(OSPlatform.Linux))
            return Path.Combine("runtimes", "linux-x64", "native", "libpjsua2.so");

        return "pjsua2";
    }
}
