using System.Globalization;
using System.Text.RegularExpressions;
using DecompObserver.Models;

namespace DecompObserver.Services;

public sealed record DecompTimeProgress(
    double Percent,
    double EarnedMinutes,
    double TotalMinutes,
    double EstimatedWaves,
    int CompleteStages,
    int TotalStages,
    bool IsComplete);

/// <summary>
/// Computes a time-weighted semantic decompilation progress percentage grounded in
/// empirical phase durations (~30 min setup across Stages 0-2, plus ~30 min per lifting/verification wave
/// scaled by codebase size, plus polish/export).
/// </summary>
public static class DecompProgressEstimator
{
    private const double BytesPerWave = 128.0 * 1024.0; // ~128 KB game code ≈ one 30-minute wave
    private const double SetupStageMinutes = 10.0;      // Stages 0, 1, 2 => 30 min total
    private const double MinutesPerWave = 30.0;
    private const double MinWaves = 2.0;
    private const double MaxWaves = 120.0;

    private static readonly Regex FractionDenominatorRegex = new(@"/\s*([\d,]+)", RegexOptions.Compiled);
    private static readonly Regex LeadingCountRegex = new(@"^\s*([\d,]+)\b", RegexOptions.Compiled);

    public static DecompTimeProgress Compute(GameCanvasSnapshot snap)
    {
        ArgumentNullException.ThrowIfNull(snap);

        List<PipelineStep> steps = snap.PipelineSteps
            .Where(s => !string.Equals(s.DetailKind, "port", StringComparison.OrdinalIgnoreCase))
            .ToList();
        int totalStages = steps.Count;
        if (totalStages == 0)
        {
            return new DecompTimeProgress(0.0, 0.0, 0.0, 0.0, 0, 0, false);
        }

        int completeStages = steps.Count(s => s.Percent >= 99.95);
        double estimatedWaves = EstimateWaveCount(snap);
        double liftVerifyMinutes = estimatedWaves * MinutesPerWave;
        double polishMinutes = Math.Clamp(15.0 + (estimatedWaves * 0.75), 15.0, 45.0);

        bool hasSeparateVerify = steps.Any(s => string.Equals(s.DetailKind, "verify", StringComparison.OrdinalIgnoreCase));
        bool hasStartedDecompWork = steps.Any(s =>
            !string.Equals(s.DetailKind, "intake", StringComparison.OrdinalIgnoreCase)
            && s.Percent > 0.0);

        double totalMinutes = 0.0;
        double earnedMinutes = 0.0;

        foreach (PipelineStep step in steps)
        {
            double weight = GetStageWeightMinutes(step.DetailKind, liftVerifyMinutes, polishMinutes, hasSeparateVerify);
            double stepPct = Math.Clamp(step.Percent, 0.0, 100.0);
            totalMinutes += weight;
            earnedMinutes += weight * (stepPct / 100.0);
        }

        if (!hasStartedDecompWork)
        {
            return new DecompTimeProgress(
                Percent: 0.0,
                EarnedMinutes: 0.0,
                TotalMinutes: totalMinutes,
                EstimatedWaves: estimatedWaves,
                CompleteStages: 0,
                TotalStages: totalStages,
                IsComplete: false);
        }

        bool isComplete = totalStages > 0 && completeStages == totalStages;
        double percent = totalMinutes > 0.0
            ? Math.Clamp((earnedMinutes / totalMinutes) * 100.0, 0.0, 100.0)
            : 0.0;

        if (isComplete)
        {
            percent = 100.0;
            earnedMinutes = totalMinutes;
        }
        else
        {
            // Never mark 100% ready while any pipeline gate or export remains incomplete.
            percent = Math.Min(percent, 99.4);
        }

        return new DecompTimeProgress(
            Percent: Math.Round(percent, 1),
            EarnedMinutes: earnedMinutes,
            TotalMinutes: totalMinutes,
            EstimatedWaves: estimatedWaves,
            CompleteStages: completeStages,
            TotalStages: totalStages,
            IsComplete: isComplete);
    }

    public static string FormatDuration(double minutes)
    {
        if (minutes <= 0.5) return "0m";
        if (minutes < 60.0) return $"{Math.Max(1, Math.Round(minutes)):0}m";
        double hours = minutes / 60.0;
        return hours < 10.0 ? $"{hours:0.0}h" : $"{hours:0}h";
    }

    private static double GetStageWeightMinutes(
        string? detailKind,
        double liftVerifyMinutes,
        double polishMinutes,
        bool hasSeparateVerify)
    {
        string kind = (detailKind ?? "").Trim().ToLowerInvariant();
        return kind switch
        {
            "intake" or "symbols" or "types" => SetupStageMinutes,
            "clean_c" => hasSeparateVerify ? liftVerifyMinutes * 0.80 : liftVerifyMinutes,
            "verify" => liftVerifyMinutes * 0.20,
            "decomp" => liftVerifyMinutes,
            "publish" or "port" => polishMinutes,
            _ => 15.0
        };
    }

    private static double EstimateWaveCount(GameCanvasSnapshot snap)
    {
        long codeBytes = snap.TotalCodeBytes > 0
            ? snap.TotalCodeBytes
            : snap.Units
                .Where(u => !string.Equals(u.Category, "recomp", StringComparison.OrdinalIgnoreCase))
                .Sum(u => Math.Max(0L, u.SizeBytes));

        if (codeBytes > 0)
        {
            return Math.Clamp(codeBytes / BytesPerWave, MinWaves, MaxWaves);
        }

        PipelineStep? symbolsStep = snap.PipelineSteps.FirstOrDefault(s =>
            string.Equals(s.DetailKind, "symbols", StringComparison.OrdinalIgnoreCase));
        if (symbolsStep is not null && TryParseTokenNumber(symbolsStep.Detail, FractionDenominatorRegex, out long funcTotal) && funcTotal > 0)
        {
            return Math.Clamp(funcTotal / 250.0, MinWaves, MaxWaves);
        }

        PipelineStep? intakeStep = snap.PipelineSteps.FirstOrDefault(s =>
            string.Equals(s.DetailKind, "intake", StringComparison.OrdinalIgnoreCase));
        if (intakeStep is not null && TryParseTokenNumber(intakeStep.Detail, LeadingCountRegex, out long unitTotal) && unitTotal > 0)
        {
            return Math.Clamp(unitTotal / 250.0, MinWaves, MaxWaves);
        }

        return 6.0;
    }

    private static bool TryParseTokenNumber(string? text, Regex regex, out long value)
    {
        value = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        Match m = regex.Match(text);
        if (!m.Success) return false;
        string digits = m.Groups[1].Value.Replace(",", "", StringComparison.Ordinal);
        return long.TryParse(digits, NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
    }

    public static void RunSelfTest()
    {
        static GameCanvasSnapshot BuildSnap(long codeBytes, double s0, double s1, double s2, double s3, double s4, double s5) => new()
        {
            Title = "Test Game",
            TotalCodeBytes = codeBytes,
            PipelineSteps =
            [
                new PipelineStep { StepNumber = "0", DetailKind = "intake", Percent = s0 },
                new PipelineStep { StepNumber = "1", DetailKind = "symbols", Percent = s1 },
                new PipelineStep { StepNumber = "2", DetailKind = "types", Percent = s2 },
                new PipelineStep { StepNumber = "3", DetailKind = "clean_c", Percent = s3 },
                new PipelineStep { StepNumber = "4", DetailKind = "verify", Percent = s4 },
                new PipelineStep { StepNumber = "5", DetailKind = "publish", Percent = s5 }
            ]
        };

        // 0. Imported / intake-only project (no post-intake decomp work started) => strictly 0.0%
        DecompTimeProgress intakeOnly = Compute(BuildSnap(1_000_000, 100, 0, 0, 0, 0, 0));
        if (intakeOnly.IsComplete || intakeOnly.Percent > 0.0)
        {
            throw new InvalidOperationException($"Intake-only project must report 0.0%, got {intakeOnly.Percent}% (complete={intakeOnly.IsComplete}).");
        }

        // 1. Mercenaries-scale (~3.06 MB) setup only (Stages 0-2 = 100%, lift 0%): ~30m / ~750m (~4%), NOT 50%
        DecompTimeProgress mercSetup = Compute(BuildSnap(3_058_264, 100, 100, 100, 0, 0, 0));
        if (mercSetup.Percent is < 2.0 or > 6.0)
        {
            throw new InvalidOperationException($"Mercenaries setup-only estimate out of expected 2..6% range: {mercSetup.Percent}%");
        }

        // 2. Mercenaries live state (Stages 0-2 = 100%, Clean/Verify = 4.79%, Ready = 3.83%): ~8.4%, NOT 52.2%
        DecompTimeProgress mercLive = Compute(BuildSnap(3_058_264, 100, 100, 100, 4.79, 4.79, 3.83));
        if (mercLive.Percent is < 6.5 or > 10.5)
        {
            throw new InvalidOperationException($"Mercenaries live estimate out of expected 6.5..10.5% range: {mercLive.Percent}%");
        }

        // 3. Smaller game setup completes a much higher fraction of total project time than a huge 3 MB game
        DecompTimeProgress smallSetup = Compute(BuildSnap(300_000, 100, 100, 100, 0, 0, 0));
        if (smallSetup.Percent <= mercSetup.Percent)
        {
            throw new InvalidOperationException($"Smaller game setup ({smallSetup.Percent}%) must exceed larger game setup ({mercSetup.Percent}%).");
        }

        // 4. All code lifted (100%) but polish/export incomplete (80%) must remain < 99.95% and not complete
        DecompTimeProgress unexported = Compute(BuildSnap(1_000_000, 100, 100, 100, 100, 100, 80));
        if (unexported.IsComplete || unexported.Percent >= 99.95)
        {
            throw new InvalidOperationException($"Unexported project must stay < 99.95%, got {unexported.Percent}% (complete={unexported.IsComplete}).");
        }

        // 5. All stages 100% => exactly 100% & IsComplete
        DecompTimeProgress full = Compute(BuildSnap(1_000_000, 100, 100, 100, 100, 100, 100));
        if (!full.IsComplete || Math.Abs(full.Percent - 100.0) > 0.01)
        {
            throw new InvalidOperationException($"Full project expected 100% complete, got {full.Percent}% (complete={full.IsComplete}).");
        }

        Console.WriteLine("[self-test] DecompProgressEstimator time-weighted model (OK)");
    }
}
