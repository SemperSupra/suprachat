using System.Security.Cryptography;
using System.Text.Json;
using Microsoft.Playwright;

namespace SupraChat.WebViewOracle;

internal static class ChromiumVersionOracle
{
    private sealed record Pin(string Version, string Revision, string ExecutableSha256, bool ExpectsAbort);

    private static readonly Pin Affected = new("153.0.8010.12", "1681091",
        "addfa79abb060e1e514e155ed745d4bf96140bca402735958bb4e223aea0b98c", true);
    private static readonly Pin Fixed = new("157.0.8103.15", "1717349",
        "221fd6916ef2646d1f838470422a7caa1205d3d10ef99de2ca39bc37deeebce8", false);

    internal static async Task<int> RunAsync(string affectedExecutable, string fixedExecutable)
    {
        try
        {
            using var playwright = await Playwright.CreateAsync();
            var passed = true;
            // Reverse both version order and within-version treatment order in block two.
            foreach (var (pin, executable, reverse) in new[]
            {
                (Affected, affectedExecutable, false), (Fixed, fixedExecutable, false),
                (Fixed, fixedExecutable, true), (Affected, affectedExecutable, true)
            })
                passed &= await RunArmAsync(playwright, pin, executable, reverse);

            Console.WriteLine(passed ? "R3F_EXPECTED_DIFFERENTIAL_OBSERVED" : "R3F_DIFFERENTIAL_UNQUALIFIED");
            return passed ? 0 : 1;
        }
        catch
        {
            Console.WriteLine("R3F_UNKNOWN_DRIVER_SETUP");
            return 1;
        }
    }

    private static async Task<bool> RunArmAsync(IPlaywright playwright, Pin pin, string executable, bool reverse)
    {
        var stage = "verify-executable";
        string? actualHash = null;
        string? runtimeVersion = null;
        string? immediate = null;
        string? held = null;
        string? controlFailure = null;
        var disposition = "UNKNOWN";
        try
        {
            var path = Path.GetFullPath(executable);
            using (var stream = File.OpenRead(path))
                actualHash = Convert.ToHexStringLower(SHA256.HashData(stream));
            if (actualHash != pin.ExecutableSha256)
                return false;

            stage = "launch";
            await using var browser = await playwright.Chromium.LaunchAsync(new()
            {
                Headless = true,
                ExecutablePath = path,
                Timeout = 15000
            });
            stage = "verify-runtime-version";
            runtimeVersion = Version.TryParse(browser.Version, out _) ? browser.Version : null;
            if (runtimeVersion != pin.Version)
                return false;

            stage = "controls-and-cells";
            (immediate, held) = await ProtocolDomOracle.RunVersionBlockAsync(browser, reverse, allowFetchFinishDisagreement: pin.Version == Fixed.Version);
            stage = "observed";
            var heldMatches = pin.ExpectsAbort
                ? ObservedAffectedSignature(held)
                : ObservedFixedSignature(held);
            var passed = immediate.StartsWith("immediate-cdp[pass:", StringComparison.Ordinal) && heldMatches;
            disposition = passed ? "EXPECTED_ARM_OBSERVED" : "UNQUALIFIED_ARM";
            return passed;
        }
        catch
        {
            if (stage == "controls-and-cells")
                controlFailure = ProtocolDomOracle.FailureStage;
            return false;
        }
        finally
        {
            // Emit fixed fixture evidence only. Never include a path, URL, payload, or exception string.
            Console.WriteLine(JsonSerializer.Serialize(new
            {
                schema = "suprachat-r3f-version-arm/v1",
                provenance = "google-chrome-for-testing/win64/chrome-headless-shell",
                playwright = "1.63.0",
                version = pin.Version,
                revision = pin.Revision,
                runtime_version = runtimeVersion,
                executable_sha256 = actualHash,
                block = reverse ? "held-first" : "immediate-first",
                stage,
                disposition,
                control_failure = controlFailure,
                negative_witness = ProtocolDomOracle.NegativeWitness,
                controls = immediate is null ? "UNQUALIFIED" : "positive-short-abort-truncation-page-abort-missing-end-pass",
                immediate,
                held
            }));
        }
    }

    // Controlled offline source-authored category vectors. No provider, browser,
    // profile, external endpoint, or application payload is involved.
    internal static int RunClassifierSelfTest()
    {
        const string affected = "first-write-250-cdp[fail:treatment-A-transport-finished:sw=observed:sc=observed:pf=timeout:cf=timeout:rf=timeout:body=fault:request-failed=yes:expected=145:submitted=145:aborted=0:write=writes-returned:failure=aborted:cdp=aborted:cancelled=yes:client=complete:client-bytes=145:client-body=equal:parser-render=pass:hold-ms=250]";
        const string fixedArm = "first-write-250-cdp[pass:hold-ms=263:sw=observed:sc=observed:pf=observed:cf=observed:rf=observed:body=equal:request-failed=no:expected=145:submitted=145:aborted=0:write=writes-returned:failure=not-observed:cdp=not-observed:cancelled=unknown:client=complete:client-bytes=145:client-body=equal]";
        var checkedCases = 0;
        var failures = new List<string>();
        void Check(string id, bool actual, bool expected)
        {
            checkedCases++;
            if (actual != expected) failures.Add(id);
        }

        Check("affected-positive", ObservedAffectedSignature(affected), true);
        Check("affected-clock-contradiction", ObservedAffectedSignature(
            affected.Replace(":cf=timeout:", ":cf=observed:", StringComparison.Ordinal)), false);
        Check("affected-byte-mismatch", ObservedAffectedSignature(
            affected.Replace(":submitted=145:", ":submitted=144:", StringComparison.Ordinal)), false);
        Check("affected-wrong-failure", ObservedAffectedSignature(
            affected.Replace(":failure=aborted:", ":failure=not-observed:", StringComparison.Ordinal)), false);
        Check("affected-truncated", ObservedAffectedSignature(affected[..^18]), false);
        Check("fixed-positive", ObservedFixedSignature(fixedArm), true);
        Check("fixed-failed-page-witness", ObservedFixedSignature(
            fixedArm.Replace(":pf=observed:", ":pf=timeout:", StringComparison.Ordinal)), false);
        Check("fixed-missing-body", ObservedFixedSignature(
            fixedArm.Replace(":body=equal:", ":body=fault:", StringComparison.Ordinal)), false);
        Check("fixed-truncated", ObservedFixedSignature(fixedArm[..^16]), false);
        Console.WriteLine(failures.Count == 0
            ? $"R3F_CLASSIFIER_SYNTHETIC_PASS checks={checkedCases}"
            : $"R3F_CLASSIFIER_SYNTHETIC_FAIL checks={checkedCases} rejected={string.Join(",", failures)}");
        return failures.Count == 0 ? 0 : 1;
    }

    private static bool ObservedFixedSignature(string held) =>
        held.StartsWith("first-write-250-cdp[pass:", StringComparison.Ordinal);

    private static bool ObservedAffectedSignature(string held) =>
        held.StartsWith("first-write-250-cdp[fail:treatment-A-transport-finished:sw=observed:sc=observed:pf=timeout:",
            StringComparison.Ordinal) &&
        held.Contains(":body=fault:request-failed=yes:", StringComparison.Ordinal) &&
        held.Contains(":aborted=0:write=writes-returned:failure=aborted:cdp=aborted:cancelled=yes:", StringComparison.Ordinal) &&
        held.Contains(":client-body=equal:parser-render=pass:", StringComparison.Ordinal);
}
