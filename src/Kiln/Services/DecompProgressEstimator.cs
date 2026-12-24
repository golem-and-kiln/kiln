using System.Globalization;
using System.Text;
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
    bool IsComplete,
    double RemainingMinutes = 0.0,
    double PriorTotalMinutes = 0.0,
    double LivePaceWeight = 0.0,
    double AvgLiftedFnBytes = 0.0,
    double AvgRemainingFnBytes = 0.0,
    string? BreakdownSummary = null);

/// <summary>
/// Computes a time-weighted semantic decompilation progress percentage and ETA using:
/// 1) A two-factor prior combining game code bytes, function count, and platform complexity,
/// 2) Bottom-up leaf-first skew awareness (lifted vs remaining function weight),
/// 3) Optional Bayesian blending with empirical live session throughput.
/// </summary>
public static class DecompProgressEstimator
{
    private const double MinutesPerWave = 30.0;
    private const double MinWaves = 2.0;
    private const double MaxWaves = 120.0;

    private static readonly Regex FractionDenominatorRegex = new(@"/\s*([\d,]+)", RegexOptions.Compiled);
    private static readonly Regex LeadingCountRegex = new(@"^\s*([\d,]+)\b", RegexOptions.Compiled);

    public static DecompTimeProgress Compute(GameCanvasSnapshot snap, DecompPaceStats? livePace = null)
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
        (long codeBytes, long gameFuncs, long totalFuncs) = ResolveScaleMetrics(snap, steps);
        long sdkFuncs = Math.Max(0L, totalFuncs - gameFuncs);
        double platformFactor = GetPlatformComplexityFactor(snap.PlatformId);
        double liftVerifyMinutes = Math.Clamp(LiftVerifyCostMinutes(codeBytes, gameFuncs, platformFactor), 45.0, 3600.0);
        double estimatedWaves = Math.Clamp(liftVerifyMinutes / MinutesPerWave, MinWaves, MaxWaves);
        double polishMinutes = Math.Clamp(15.0 + (codeBytes / 1024.0) * 0.012 + gameFuncs * 0.0012, 15.0, 90.0);

        bool hasSeparateVerify = steps.Any(s => string.Equals(s.DetailKind, "verify", StringComparison.OrdinalIgnoreCase));
        bool hasStartedDecompWork = steps.Any(s =>
            !string.Equals(s.DetailKind, "intake", StringComparison.OrdinalIgnoreCase)
            && s.Percent > 0.0);

        double priorTotalMinutes = 0.0;
        double earnedMinutes = 0.0;
        double setupMinutes = 0.0;
        double liftStageMinutes = 0.0;
        double polishStageMinutes = 0.0;
        double priorLiftEarned = 0.0;

        DecompAppraisalMetrics? ap = snap.Appraisal;
        bool hasSkewTelemetry = ap is { IsExamined: true, GameCodeBytes: > 0, GameFunctions: > 0, LiftedFunctions: > 0, LiftedCodeBytes: > 0 };
        double avgLiftedFnBytes = hasSkewTelemetry ? (double)ap!.LiftedCodeBytes / ap.LiftedFunctions : 0.0;
        double avgRemainingFnBytes = hasSkewTelemetry && ap!.GameFunctions > ap.LiftedFunctions
            ? (double)Math.Max(0L, ap.GameCodeBytes - ap.LiftedCodeBytes) / (ap.GameFunctions - ap.LiftedFunctions)
            : 0.0;

        double? skewBaseLiftPct = null;
        double pureBytePct = 0.0;
        if (hasSkewTelemetry)
        {
            double liftedCost = LiftVerifyCostMinutes(ap!.LiftedCodeBytes, ap.LiftedFunctions, platformFactor);
            double totalCost = Math.Max(1.0, LiftVerifyCostMinutes(ap.GameCodeBytes, ap.GameFunctions, platformFactor));
            skewBaseLiftPct = Math.Clamp((liftedCost / totalCost) * 100.0, 0.0, 100.0);
            pureBytePct = Math.Clamp((ap.LiftedCodeBytes * 100.0) / ap.GameCodeBytes, 0.0, 100.0);
        }

        foreach (PipelineStep step in steps)
        {
            string kind = (step.DetailKind ?? "").Trim().ToLowerInvariant();
            double weight = GetStageWeightMinutes(kind, gameFuncs, sdkFuncs, liftVerifyMinutes, polishMinutes, hasSeparateVerify);
            double stepPct = Math.Clamp(step.Percent, 0.0, 100.0);
            double effectivePct = stepPct;

            if (skewBaseLiftPct.HasValue && kind is "clean_c" or "verify" or "decomp" && stepPct > 0.0)
            {
                double adjusted = skewBaseLiftPct.Value;
                if (stepPct < pureBytePct - 0.5 && pureBytePct > 0.01)
                {
                    adjusted *= Math.Clamp(stepPct / pureBytePct, 0.0, 1.0);
                }
                if (ap!.LiftedFunctions < ap.GameFunctions || stepPct < 99.95)
                {
                    adjusted = Math.Min(adjusted, 99.9);
                }
                effectivePct = Math.Clamp(adjusted, 0.0, 100.0);
            }

            double earned = weight * (effectivePct / 100.0);
            priorTotalMinutes += weight;
            earnedMinutes += earned;

            if (kind is "intake" or "symbols" or "types")
                setupMinutes += weight;
            else if (kind is "clean_c" or "verify" or "decomp")
            {
                liftStageMinutes += weight;
                priorLiftEarned += earned;
            }
            else if (kind is "publish")
                polishStageMinutes += weight;
        }

        if (!hasStartedDecompWork)
        {
            string preSummary = BuildBreakdownSummary(
                codeBytes, gameFuncs, ap, priorTotalMinutes, priorTotalMinutes,
                setupMinutes, liftStageMinutes, polishStageMinutes,
                avgLiftedFnBytes, avgRemainingFnBytes, livePace: null, liveWeightUsed: 0.0);

            return new DecompTimeProgress(
                Percent: 0.0,
                EarnedMinutes: 0.0,
                TotalMinutes: priorTotalMinutes,
                EstimatedWaves: estimatedWaves,
                CompleteStages: 0,
                TotalStages: totalStages,
                IsComplete: false,
                RemainingMinutes: priorTotalMinutes,
                PriorTotalMinutes: priorTotalMinutes,
                LivePaceWeight: 0.0,
                AvgLiftedFnBytes: avgLiftedFnBytes,
                AvgRemainingFnBytes: avgRemainingFnBytes,
                BreakdownSummary: preSummary);
        }

        bool isComplete = totalStages > 0 && completeStages == totalStages;
        double totalMinutes = priorTotalMinutes;
        double remainingMinutes = Math.Max(0.0, priorTotalMinutes - earnedMinutes);
        double liveWeightUsed = 0.0;

        if (isComplete)
        {
            earnedMinutes = priorTotalMinutes;
            remainingMinutes = 0.0;
        }
        else if (livePace is { LiveWeight: > 0.0 } p)
        {
            double priorRemLift = Math.Max(0.0, liftStageMinutes - priorLiftEarned);
            double remBytes = ap is { GameCodeBytes: > 0 }
                ? Math.Max(0L, ap.GameCodeBytes - ap.LiftedCodeBytes)
                : (liftStageMinutes > 0 ? codeBytes * (priorRemLift / liftStageMinutes) : 0.0);
            double remFuncs = ap is { GameFunctions: > 0 }
                ? Math.Max(0L, ap.GameFunctions - ap.LiftedFunctions)
                : (liftStageMinutes > 0 ? gameFuncs * (priorRemLift / liftStageMinutes) : 0.0);

            if (priorRemLift > 0.1 && (remBytes > 0.0 || remFuncs > 0.0))
            {
                double remByBytes = remBytes > 0.0 && p.BytesPerHour > 0.0 ? (remBytes / p.BytesPerHour) * 60.0 : priorRemLift;
                double remByFuncs = remFuncs > 0.0 && p.FuncsPerHour > 0.0 ? (remFuncs / p.FuncsPerHour) * 60.0 : priorRemLift;
                double liveRemLift = (p.BytesPerHour > 0.0 && p.FuncsPerHour > 0.0)
                    ? (0.55 * remByBytes + 0.45 * remByFuncs)
                    : (p.BytesPerHour > 0.0 ? remByBytes : remByFuncs);

                liveRemLift = Math.Clamp(liveRemLift, priorRemLift * 0.25, priorRemLift * 3.0);
                double blendedRemLift = (1.0 - p.LiveWeight) * priorRemLift + p.LiveWeight * liveRemLift;
                double otherRemaining = Math.Max(0.0, remainingMinutes - priorRemLift);
                remainingMinutes = otherRemaining + blendedRemLift;
                totalMinutes = earnedMinutes + remainingMinutes;
                liveWeightUsed = p.LiveWeight;
            }
        }

        double percent = isComplete
            ? 100.0
            : (totalMinutes > 0.0 ? Math.Min(99.4, Math.Clamp((earnedMinutes / totalMinutes) * 100.0, 0.0, 100.0)) : 0.0);

        string summary = BuildBreakdownSummary(
            codeBytes, gameFuncs, ap, totalMinutes, remainingMinutes,
            setupMinutes, Math.Max(0.0, priorLiftEarned + (remainingMinutes - Math.Max(0.0, priorTotalMinutes - earnedMinutes - Math.Max(0.0, liftStageMinutes - priorLiftEarned)))),
            polishStageMinutes, avgLiftedFnBytes, avgRemainingFnBytes, livePace, liveWeightUsed, priorTotalMinutes);

        return new DecompTimeProgress(
            Percent: Math.Round(percent, 1),
            EarnedMinutes: earnedMinutes,
            TotalMinutes: totalMinutes,
            EstimatedWaves: estimatedWaves,
            CompleteStages: completeStages,
            TotalStages: totalStages,
            IsComplete: isComplete,
            RemainingMinutes: remainingMinutes,
            PriorTotalMinutes: priorTotalMinutes,
            LivePaceWeight: liveWeightUsed,
            AvgLiftedFnBytes: avgLiftedFnBytes,
            AvgRemainingFnBytes: avgRemainingFnBytes,
            BreakdownSummary: summary);
    }

    public static string FormatDuration(double minutes)
    {
        if (minutes <= 0.5) return "0m";
        if (minutes < 60.0) return $"{Math.Max(1, Math.Round(minutes)):0}m";
        double hours = minutes / 60.0;
        return hours < 10.0 ? $"{hours:0.0}h" : $"{hours:0}h";
    }

    private static double LiftVerifyCostMinutes(double bytes, double funcs, double platformFactor)
        => ((Math.Max(0.0, bytes) / 1024.0) * 0.115 + Math.Max(0.0, funcs) * 0.022) * platformFactor;

    private static double GetPlatformComplexityFactor(string? platformId)
        => (platformId ?? "").Trim().ToLowerInvariant() switch
        {
            "ps2" => 1.00,
            "pc" => 1.05,
            "ps1" => 0.92,
            "n64" => 0.90,
            "psp" => 0.95,
            "psvita" => 1.05,
            "wiiu" => 1.05,
            _ => 1.00
        };

    private static double GetDefaultAvgFunctionBytes(string? platformId)
        => (platformId ?? "").Trim().ToLowerInvariant() switch
        {
            "pc" => 320.0,
            "ps2" => 340.0,
            "ps1" => 360.0,
            "n64" => 360.0,
            _ => 340.0
        };

    private static double GetStageWeightMinutes(
        string kind,
        long gameFuncs,
        long sdkFuncs,
        double liftVerifyMinutes,
        double polishMinutes,
        bool hasSeparateVerify)
    {
        bool isHeavyEngineQuarantine = gameFuncs > 0 && sdkFuncs > gameFuncs * 2;
        return kind switch
        {
            "intake" => 5.0,
            "symbols" => isHeavyEngineQuarantine
                ? Math.Clamp(5.0 + Math.Max(0L, gameFuncs) * 0.0018, 5.0, 10.0)
                : Math.Clamp(5.0 + Math.Max(0L, gameFuncs) * 0.0025, 5.0, 35.0),
            "types" => Math.Clamp(10.0 + Math.Max(0L, gameFuncs) * 0.0040, 10.0, 55.0),
            "clean_c" => hasSeparateVerify ? liftVerifyMinutes * 0.80 : liftVerifyMinutes,
            "verify" => liftVerifyMinutes * 0.20,
            "decomp" => liftVerifyMinutes,
            "publish" or "port" => polishMinutes,
            _ => 15.0
        };
    }

    private static (long CodeBytes, long GameFuncs, long TotalFuncs) ResolveScaleMetrics(
        GameCanvasSnapshot snap,
        List<PipelineStep> steps)
    {
        long codeBytes = snap.Appraisal is { GameCodeBytes: > 0 } a
            ? a.GameCodeBytes
            : (snap.TotalCodeBytes > 0
                ? snap.TotalCodeBytes
                : snap.Units
                    .Where(u => !string.Equals(u.Category, "recomp", StringComparison.OrdinalIgnoreCase))
                    .Sum(u => Math.Max(0L, u.SizeBytes)));

        long gameFuncs = snap.Appraisal is { GameFunctions: > 0 } af ? af.GameFunctions : 0L;
        long sdkFuncs = snap.Appraisal is { SdkFunctions: > 0 } sf ? sf.SdkFunctions : 0L;
        long totalFuncs = gameFuncs + sdkFuncs;

        if (totalFuncs <= 0)
        {
            PipelineStep? symbolsStep = steps.FirstOrDefault(s =>
                string.Equals(s.DetailKind, "symbols", StringComparison.OrdinalIgnoreCase));
            if (symbolsStep is not null && TryParseTokenNumber(symbolsStep.Detail, FractionDenominatorRegex, out long parsedSymTotal) && parsedSymTotal > 0)
            {
                totalFuncs = parsedSymTotal;
            }
            else
            {
                PipelineStep? intakeStep = steps.FirstOrDefault(s =>
                    string.Equals(s.DetailKind, "intake", StringComparison.OrdinalIgnoreCase));
                if (intakeStep is not null && TryParseTokenNumber(intakeStep.Detail, LeadingCountRegex, out long parsedUnitTotal) && parsedUnitTotal > 0)
                {
                    totalFuncs = parsedUnitTotal;
                }
            }
        }

        if (codeBytes <= 0 && totalFuncs > 0)
        {
            codeBytes = (long)Math.Round(totalFuncs * GetDefaultAvgFunctionBytes(snap.PlatformId));
        }
        else if (codeBytes <= 0)
        {
            codeBytes = 768L * 1024L;
        }

        if (gameFuncs <= 0)
        {
            gameFuncs = totalFuncs > 0
                ? totalFuncs
                : Math.Max(1L, (long)Math.Round(codeBytes / GetDefaultAvgFunctionBytes(snap.PlatformId)));
        }

        if (totalFuncs <= 0)
        {
            totalFuncs = gameFuncs;
        }

        return (codeBytes, gameFuncs, totalFuncs);
    }

    private static string BuildBreakdownSummary(
        long codeBytes,
        long gameFuncs,
        DecompAppraisalMetrics? ap,
        double totalMinutes,
        double remainingMinutes,
        double setupMinutes,
        double liftMinutes,
        double polishMinutes,
        double avgLiftedFnBytes,
        double avgRemainingFnBytes,
        DecompPaceStats? livePace,
        double liveWeightUsed,
        double? priorTotalOverride = null)
    {
        double priorTotal = priorTotalOverride ?? totalMinutes;
        var sb = new StringBuilder();
        if (liveWeightUsed > 0.0 && livePace is not null)
        {
            sb.Append($"Model: Prior ~{FormatDuration(priorTotal)} · Blended {(int)Math.Round(liveWeightUsed * 100)}% with {livePace.SourceLabel} ({FormatRateBytes(livePace.BytesPerHour)}, {livePace.FuncsPerHour:N0} fns/h)");
        }
        else
        {
            sb.Append($"Model: Two-factor prior (~{FormatDuration(priorTotal)} est. · bytes + function density)");
        }

        string sizeLabel = codeBytes >= 1_048_576 ? $"{codeBytes / 1_048_576.0:F2} MB" : $"{codeBytes / 1024.0:F0} KB";
        sb.AppendLine();
        if (ap is { IsExamined: true, LiftedFunctions: > 0 } && avgLiftedFnBytes > 0.0)
        {
            string skew = avgRemainingFnBytes > 0.0
                ? $" · avg {avgLiftedFnBytes:0} B/fn lifted vs {avgRemainingFnBytes:0} B/fn left"
                : $" · avg {avgLiftedFnBytes:0} B/fn lifted";
            sb.Append($"{sizeLabel} · {ap.LiftedFunctions:N0}/{gameFuncs:N0} game fns lifted{skew}");
        }
        else if (ap is { IsExamined: true })
        {
            sb.Append($"{sizeLabel} · {gameFuncs:N0} game fns ({ap.SdkFunctions:N0} SDK quarantined)");
        }
        else
        {
            sb.Append($"{sizeLabel} · ~{gameFuncs:N0} est. game fns");
        }

        sb.AppendLine();
        sb.Append($"~{FormatDuration(remainingMinutes)} left · Setup/Syms/Types ~{FormatDuration(setupMinutes)} · Lift/Verify ~{FormatDuration(liftMinutes)} · Polish ~{FormatDuration(polishMinutes)}");
        return sb.ToString();
    }

    private static string FormatRateBytes(double bytesPerHour)
    {
        if (bytesPerHour >= 1_048_576.0) return $"{bytesPerHour / 1_048_576.0:F2} MB/h";
        return $"{bytesPerHour / 1024.0:F0} KB/h";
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
        static GameCanvasSnapshot BuildSnap(
            long codeBytes,
            double s0, double s1, double s2, double s3, double s4, double s5,
            long gameFuncs = 0,
            long sdkFuncs = 0,
            long liftedBytes = 0,
            long liftedFuncs = 0,
            bool examined = false) => new()
        {
            PlatformId = "ps2",
            Title = "Test Game",
            TotalCodeBytes = codeBytes,
            Appraisal = (examined || gameFuncs > 0)
                ? new DecompAppraisalMetrics
                {
                    IsExamined = examined,
                    GameCodeBytes = codeBytes,
                    GameFunctions = gameFuncs,
                    SdkFunctions = sdkFuncs,
                    LiftedCodeBytes = liftedBytes,
                    LiftedFunctions = liftedFuncs
                }
                : null,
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

        // 1. Mercenaries-scale (~3.06 MB, 9,373 game fns, 3,162 SDK) setup only (Stages 0-2 = 100%, lift 0%):
        // proportional symbol/type stages should place setup around ~12..24%, NOT 50% and NOT 4%.
        DecompTimeProgress mercSetup = Compute(BuildSnap(3_058_264, 100, 100, 100, 0, 0, 0, gameFuncs: 9_373, sdkFuncs: 3_162, examined: true));
        if (mercSetup.Percent is < 10.0 or > 26.0)
        {
            throw new InvalidOperationException($"Mercenaries setup-only estimate out of expected 10..26% range: {mercSetup.Percent}%");
        }

        // 2. Same 3.0 MB code bytes, 3x denser functions (9,500 vs 3,000) => denser game must predict longer TotalMinutes
        DecompTimeProgress denseGame = Compute(BuildSnap(3_000_000, 100, 100, 100, 10, 10, 0, gameFuncs: 9_500, examined: true));
        DecompTimeProgress sparseGame = Compute(BuildSnap(3_000_000, 100, 100, 100, 10, 10, 0, gameFuncs: 3_000, examined: true));
        if (denseGame.TotalMinutes <= sparseGame.TotalMinutes * 1.25)
        {
            throw new InvalidOperationException($"Denser function game ({denseGame.TotalMinutes:0}m) must significantly exceed sparse game ({sparseGame.TotalMinutes:0}m).");
        }

        // 3. Smaller game setup completes a much higher fraction of total project time than a huge 3 MB game
        DecompTimeProgress smallSetup = Compute(BuildSnap(300_000, 100, 100, 100, 0, 0, 0, gameFuncs: 900, examined: true));
        if (smallSetup.Percent <= mercSetup.Percent)
        {
            throw new InvalidOperationException($"Smaller game setup ({smallSetup.Percent}%) must exceed larger game setup ({mercSetup.Percent}%).");
        }

        // 4. Bottom-up skew (Darkwatch-like: 31.8% bytes lifted, 47.3% fns lifted)
        DecompTimeProgress skewed = Compute(BuildSnap(
            4_953_224, 100, 50, 88, 31.8, 31.8, 25.4,
            gameFuncs: 15_892, sdkFuncs: 848,
            liftedBytes: 1_573_688, liftedFuncs: 7_524, examined: true));
        DecompTimeProgress unskewed = Compute(BuildSnap(
            4_953_224, 100, 50, 88, 31.8, 31.8, 25.4,
            gameFuncs: 15_892, sdkFuncs: 848,
            liftedBytes: 1_573_688, liftedFuncs: 5_053, examined: true));
        if (skewed.AvgRemainingFnBytes <= skewed.AvgLiftedFnBytes * 1.5 || skewed.Percent <= unskewed.Percent)
        {
            throw new InvalidOperationException($"Bottom-up skew test failed: liftedAvg={skewed.AvgLiftedFnBytes:0}, remAvg={skewed.AvgRemainingFnBytes:0}, skewed={skewed.Percent}%, unskewed={unskewed.Percent}%");
        }

        // 5. Live empirical pace blending smoothly adjusts RemainingMinutes
        var fastPace = new DecompPaceStats(
            ActiveMinutes: 180.0,
            BytesPerHour: 600_000.0,
            FuncsPerHour: 2_500.0,
            LiveWeight: 0.65,
            SampledBytes: 1_800_000,
            SampledFuncs: 7_500,
            SourceLabel: "Live telemetry (3.0h active)");
        DecompTimeProgress blended = Compute(BuildSnap(
            4_953_224, 100, 50, 88, 31.8, 31.8, 25.4,
            gameFuncs: 15_892, sdkFuncs: 848,
            liftedBytes: 1_573_688, liftedFuncs: 7_524, examined: true), fastPace);
        if (blended.LivePaceWeight <= 0.0 || blended.RemainingMinutes >= skewed.RemainingMinutes)
        {
            throw new InvalidOperationException($"Live pace blending test failed: blendedRem={blended.RemainingMinutes:0}, priorRem={skewed.RemainingMinutes:0}, weight={blended.LivePaceWeight:0.00}");
        }

        // 6. All code lifted (100%) but polish/export incomplete (80%) must remain < 99.95% and not complete
        DecompTimeProgress unexported = Compute(BuildSnap(1_000_000, 100, 100, 100, 100, 100, 80, gameFuncs: 3_000, liftedBytes: 1_000_000, liftedFuncs: 3_000, examined: true));
        if (unexported.IsComplete || unexported.Percent >= 99.95)
        {
            throw new InvalidOperationException($"Unexported project must stay < 99.95%, got {unexported.Percent}% (complete={unexported.IsComplete}).");
        }

        // 7. All stages 100% => exactly 100% & IsComplete
        DecompTimeProgress full = Compute(BuildSnap(1_000_000, 100, 100, 100, 100, 100, 100, gameFuncs: 3_000, liftedBytes: 1_000_000, liftedFuncs: 3_000, examined: true));
        if (!full.IsComplete || Math.Abs(full.Percent - 100.0) > 0.01)
        {
            throw new InvalidOperationException($"Full project expected 100% complete, got {full.Percent}% (complete={full.IsComplete}).");
        }

        // 8. Heavy-engine quarantined game (Devil's Third scale: 1.63 MB studio, 2,884 studio fns, 90,171 quarantined fns)
        // Stages 0+1 complete must reflect ~15m earned (not ~1.8h inflated by 90k quarantined engine symbols).
        DecompTimeProgress heavyQuarantine = Compute(BuildSnap(
            1_631_044, 100, 100, 0, 0, 0, 0,
            gameFuncs: 2_884, sdkFuncs: 90_171, examined: true));
        if (heavyQuarantine.EarnedMinutes > 20.0 || heavyQuarantine.Percent >= 8.0)
        {
            throw new InvalidOperationException(
                $"Heavy-engine quarantine Stage 0+1 estimate too high: {heavyQuarantine.Percent}% ({heavyQuarantine.EarnedMinutes:0.0}m / {heavyQuarantine.TotalMinutes:0.0}m)");
        }

        Console.WriteLine("[self-test] DecompProgressEstimator two-factor + skew + live pace model (OK)");
    }
}
