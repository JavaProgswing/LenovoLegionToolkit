using System.Collections.Generic;

namespace LenovoLegionToolkit.Lib.Controllers.Profiles;

/// <summary>What a setting was before a profile changed it, and what the profile changed it to.</summary>
public sealed record TweakMemory<T>(T Original, T Applied) where T : struct;

/// <summary>
/// Makes "Don't change" mean "as it was before profiles touched it". Without this, a battery profile that
/// turned the dGPU off left it off after switching to a profile that doesn't mention the GPU.
/// </summary>
public static class TweakMemory
{
    /// <param name="current">Value read from the system.</param>
    /// <param name="wanted">Value the profile asks for, or null for "Don't change".</param>
    /// <param name="memory">What was remembered from earlier profiles.</param>
    /// <returns>The value to write (null = nothing to do) and what to remember once it is written.</returns>
    public static (T? Write, TweakMemory<T>? Memory) Resolve<T>(T current, T? wanted, TweakMemory<T>? memory) where T : struct
    {
        var same = EqualityComparer<T>.Default;

        // The user changed it by hand since: their value is the new original and must not be undone.
        var ours = memory is not null && same.Equals(current, memory.Applied);
        var original = ours ? memory!.Original : current;

        if (wanted is not { } target)
            return (same.Equals(original, current) ? null : original, null);

        return (same.Equals(current, target) ? null : target,
            same.Equals(original, target) ? null : new TweakMemory<T>(original, target));
    }
}
