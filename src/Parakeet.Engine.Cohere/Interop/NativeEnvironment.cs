using System.Runtime.InteropServices;

namespace Parakeet.Engine.Cohere.Interop;

/// <summary>
/// Sets an environment variable so that <c>getenv</c> inside a loaded native library can see it.
/// </summary>
/// <remarks>
/// <para>
/// <b><see cref="Environment.SetEnvironmentVariable(string, string?)"/> does not do this on
/// Windows</b>, and the failure is silent. It calls <c>SetEnvironmentVariableW</c>, which updates
/// the process environment block, while the UCRT keeps a separate table that it populates once at
/// startup and thereafter only through <c>_putenv</c>. ggml reads its knobs with <c>getenv</c>, so
/// a value set the managed way is invisible to it and the call appears to do nothing.
/// </para>
/// <para>
/// Measured rather than assumed. Setting <c>GGML_VK_DISABLE_BFLOAT16=1</c> through
/// <c>Environment.SetEnvironmentVariable</c> before loading a model left the load failing exactly
/// as it does with no variable set; the same value through <c>ucrtbase!_putenv</c> in the same
/// position made it load. See docs/UNPROVEN.md.
/// </para>
/// <para>
/// Both are written: the CRT copy is what native code reads, and the managed copy keeps
/// <see cref="Environment.GetEnvironmentVariable(string)"/> agreeing with it, so a later reader in
/// managed code is not told something different from what the library was given.
/// </para>
/// <para>
/// This must run <em>before</em> the variable is read. ggml reads its Vulkan knobs during device
/// initialisation, which happens inside the model load, and that initialisation happens once per
/// process — setting a knob after a failed load and trying again does not re-read it, it crashes.
/// </para>
/// </remarks>
internal static partial class NativeEnvironment
{
    public static bool ConfigureVulkanBFloat16(bool disable) =>
        disable && !IsSet(CohereEngine.VulkanDisableBFloat16Variable)
                && Set(CohereEngine.VulkanDisableBFloat16Variable, "1");

    /// <summary>
    /// Sets <paramref name="name"/> for both managed code and any native library in this process.
    /// </summary>
    /// <returns>
    /// <see langword="true"/> when the native table was updated. On failure the managed copy
    /// is left alone so a future attempt can retry.
    /// </returns>
    public static bool Set(string name, string value)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(name);
        ArgumentNullException.ThrowIfNull(value);

        try
        {
            var status = OperatingSystem.IsWindows()
                ? CrtPutEnv($"{name}={value}")
                : SetEnv(name, value, overwrite: 1);
            if (status != 0)
            {
                System.Diagnostics.Trace.TraceWarning($"Could not set {name} in the native environment (status {status}).");
                return false;
            }
        }
        catch (Exception ex) when (ex is DllNotFoundException or EntryPointNotFoundException)
        {
            System.Diagnostics.Trace.TraceWarning($"Could not set {name} in the native environment: {ex.Message}");
            return false;
        }

        Environment.SetEnvironmentVariable(name, value);
        return true;
    }

    /// <summary>True when the variable already has a value, from any source.</summary>
    public static bool IsSet(string name) =>
        !string.IsNullOrEmpty(Environment.GetEnvironmentVariable(name));

    [LibraryImport("ucrtbase.dll", EntryPoint = "_putenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int CrtPutEnv(string assignment);

    [LibraryImport("libc", EntryPoint = "setenv", StringMarshalling = StringMarshalling.Utf8)]
    private static partial int SetEnv(string name, string value, int overwrite);
}
