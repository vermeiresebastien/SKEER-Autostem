using System;
using System.IO;
using System.Text;
using StemForge.Core.Live;
using Xunit;

namespace StemForge.Tests;

/// <summary>
/// Whether the release binary really holds none of the test hooks.
///
/// <c>OcclusionStaging</c> promises it (src/StemForge.Core/Live/Automation/OcclusionStaging.cs:17:
/// "a release binary holds none of this file - not the code, not the name of the variable, not the
/// value it looks for"), and the promise is what makes the hooks narrow rather than a feature an
/// operator could arm. Until now nothing read the binary to keep it: the guarantee rested on one
/// `<c>PropertyGroup</c>` condition, and a build that quietly defined the symbol - a Directory.Build.props,
/// a CI flag, a copy of the csproj - would have shipped a hook while every test in this repo stayed
/// green, because no test looked at the bytes.
///
/// So one file compiled twice, in both directions. The hooks build asserts that the scan can see the
/// hook names in the assembly it just made; the normal build asserts they are not there. Neither arm
/// can pass by being blind, because each also checks a string it knows the opposite about.
/// </summary>
public sealed class TestHookBinaryBoundaryTests
{
    /// <summary>The environment key the staging hook reads, and the one the controlled failure reads.</summary>
    private const string StagingVariable = "STEMFORGE_OCCLUSION_STAGING";

    private const string ControlledFailureVariable = "STEMFORGE_CONTROLLED_OCCLUSION_FAILURE";

    /// <summary>
    /// A name that is in every build of Core, hook or not: it is what a takeover refusal is booked as
    /// in <c>queue.json</c>. It is the scan's own sight-test.
    /// </summary>
    private const string AlwaysPresent = "inaccessible-identity";

    /// <summary>A name nothing in this repo defines, so a scan that finds it is broken.</summary>
    private const string NeverPresent = "SKEER-NOT-A-HOOK-NAME";

    private static string CoreBinary => typeof(LiveRunCopy).Assembly.Location;

    /// <summary>
    /// Whether a literal appears in the assembly as the compiler stores it. A string constant lives in
    /// the user-strings heap as UTF-16, while a type or member name lives in the UTF-8 names heap, so
    /// both forms are checked rather than guessed at.
    /// </summary>
    private static bool InBinary(string needle)
    {
        var bytes = File.ReadAllBytes(CoreBinary);
        return Contains(bytes, Encoding.UTF8.GetBytes(needle)) ||
               Contains(bytes, Encoding.Unicode.GetBytes(needle));
    }

    private static bool Contains(byte[] haystack, byte[] needle)
    {
        for (var i = 0; i + needle.Length <= haystack.Length; i++)
        {
            var hit = true;
            for (var j = 0; j < needle.Length; j++)
            {
                if (haystack[i + j] != needle[j])
                {
                    hit = false;
                    break;
                }
            }

            if (hit) return true;
        }

        return false;
    }

#if STEMFORGE_TEST_HOOKS
    [Fact]
    public void TheHooksBuildPutsTheHookNamesInTheBinary()
    {
        // The positive control. If this fails, the arm below that reports the names absent in a
        // normal build is reporting a scan that cannot see them at all.
        Assert.True(InBinary(StagingVariable),
            $"the hooks build did not put {StagingVariable} in {CoreBinary}");
        Assert.True(InBinary(ControlledFailureVariable),
            $"the hooks build did not put {ControlledFailureVariable} in {CoreBinary}");
    }

    [Fact]
    public void TheHooksBuildStillRefusesToSeeWhatIsNotThere()
    {
        Assert.False(InBinary(NeverPresent));
    }
#else
    [Fact]
    public void TheShippedBinaryHoldsNoHookNames()
    {
        // Same read as the hooks arm, opposite verdict: the release binary carries neither the
        // variable an operator would have to set nor the value that arms it.
        Assert.False(InBinary(StagingVariable));
        Assert.False(InBinary(ControlledFailureVariable));
    }

    [Fact]
    public void TheScanCanSeeANameThatIsInEveryBuild()
    {
        // Without this, "absent" would also be what a broken path, an empty read or a wrong encoding
        // produces. The same bytes that hide the hooks have to reveal this one.
        Assert.True(InBinary(AlwaysPresent),
            $"the scan could not find {AlwaysPresent} in {CoreBinary}, so its verdicts prove nothing");
        Assert.False(InBinary(NeverPresent));
    }
#endif
}
