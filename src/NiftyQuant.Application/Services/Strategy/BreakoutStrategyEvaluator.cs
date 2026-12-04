using NiftyQuant.Application.Common.Interfaces;
using NiftyQuant.Application.Common.Models.Strategy;
using NiftyQuant.Domain.Entities;
using NiftyQuant.Domain.Enums;

namespace NiftyQuant.Application.Services.Strategy;

public class BreakoutStrategyEvaluator : IStrategyEvaluator
{
    public StrategyFamily Family => StrategyFamily.Breakout;

    public StrategyEvaluationResult Evaluate(StrategyAnalysisContext context, MarketRegimeResult regime)
    {
        var result = new StrategyEvaluationResult
        {
            StrategyFamily = Family,
            HasSignal = false,
            Direction = SignalDirection.Wait
        };

        // Breakouts are strictly invalid in High Volatility, Sideways, or Transitional regimes
        if (regime.Regime == MarketRegimeType.HighVolatility ||
            regime.Regime == MarketRegimeType.Sideways ||
            regime.Regime == MarketRegimeType.Transitional)
        {
            return result;
        }

        var spot = context.CurrentPrice;
        var mtf = context.MultiTimeframeState;
        var snap5m = mtf.Timeframe5m;
        var snap15m = mtf.Timeframe15m;
        var options = context.OptionsReport;
        var levels = options.KeyLevels;
        var cpr = mtf.DailyCpr;
        var profile = IndexRegistry.GetProfile(context.UnderlyingKey);

        decimal? observedRvol = snap5m?.RelativeVolume;
        decimal adx = snap15m?.Adx14 ?? snap5m?.Adx14 ?? regime.AdxValue;
        decimal candle5mClose = (snap5m != null && snap5m.ClosePrice > 0m) ? snap5m.ClosePrice : spot;

        // When volume telemetry exists (futures/equities), require minimum institutional participation (RVol >= 1.1x).
        // Spot index feeds (NIFTY 50, Bank Nifty, SENSEX) carry zero tick volume (RelativeVolume == null).
        if (observedRvol.HasValue && observedRvol.Value < 1.1m)
        {
            return result;
        }

        decimal levelChaseMax = profile.VwapOverExtendedPoints;
        decimal cprChaseMax = Math.Max(40m, profile.VwapPullbackPoints);

        // 1. Bullish Breakout Evaluation (requires StrongBullish regime & active spot hold above broken level)
        if (regime.TrendAllowedBullish)
        {
            bool breaksPdh = IsBullishBreach(candle5mClose, spot, context.PreviousDayHigh, levelChaseMax, inclusive: false);
            bool breaksCallWall = IsBullishBreach(candle5mClose, spot, levels.MajorCallResistance, levelChaseMax, inclusive: true);
            bool breaksCprTop = cpr != null && cpr.IsNarrowCpr && IsBullishBreach(candle5mClose, spot, cpr.CprTop, cprChaseMax, inclusive: false);

            if (breaksPdh || breaksCallWall || breaksCprTop)
            {
                decimal levelScore;
                string levelDescription;
                decimal breakLevel;
                if (breaksCallWall)
                {
                    levelScore = 35m;
                    breakLevel = levels.MajorCallResistance;
                    levelDescription = $"Breakout above Major Call Resistance {levels.MajorCallResistance:F0} triggering Call Short-Covering squeeze.";
                }
                else if (breaksPdh)
                {
                    levelScore = 30m;
                    breakLevel = context.PreviousDayHigh;
                    levelDescription = $"Breakout above Previous Day High {context.PreviousDayHigh:F0}.";
                }
                else
                {
                    levelScore = 25m;
                    breakLevel = cpr!.CprTop;
                    levelDescription = $"Narrow CPR Breakout above Top Central Pivot {cpr.CprTop:F0}.";
                }

                bool optionsAligned = options.OptionsSentimentScore >= 10 || options.PcrAnalysis.PcrOi >= 1.0m;
                var reasons = new List<SignalReasonDto>
                {
                    new() { Category = "PriceAction", ScoreContribution = levelScore, Description = levelDescription }
                };

                decimal score = ScoreBreakoutConfirmations(
                    levelScore,
                    observedRvol,
                    adx,
                    optionsAligned,
                    $"Options flow confirms breakout: PCR {options.PcrAnalysis.PcrOi:F2}.",
                    "Strong trend expansion",
                    reasons);

                result.BullishScore = score;
                if (score >= 65m)
                {
                    ApplyTriggeredResult(result, true, score, reasons, spot - breakLevel, profile);
                    return result;
                }
            }
        }

        // 2. Bearish Breakdown Evaluation (requires StrongBearish regime & active spot hold below broken level)
        if (regime.TrendAllowedBearish)
        {
            bool breaksPdl = IsBearishBreach(candle5mClose, spot, context.PreviousDayLow, levelChaseMax, inclusive: false);
            bool breaksPutFloor = IsBearishBreach(candle5mClose, spot, levels.MajorPutSupport, levelChaseMax, inclusive: true);
            bool breaksCprBottom = cpr != null && cpr.IsNarrowCpr && IsBearishBreach(candle5mClose, spot, cpr.CprBottom, cprChaseMax, inclusive: false);

            if (breaksPdl || breaksPutFloor || breaksCprBottom)
            {
                decimal levelScore;
                string levelDescription;
                decimal breakLevel;
                if (breaksPutFloor)
                {
                    levelScore = 35m;
                    breakLevel = levels.MajorPutSupport;
                    levelDescription = $"Breakdown below Major Put Support {levels.MajorPutSupport:F0} triggering Put Long-Unwinding cascade.";
                }
                else if (breaksPdl)
                {
                    levelScore = 30m;
                    breakLevel = context.PreviousDayLow;
                    levelDescription = $"Breakdown below Previous Day Low {context.PreviousDayLow:F0}.";
                }
                else
                {
                    levelScore = 25m;
                    breakLevel = cpr!.CprBottom;
                    levelDescription = $"Narrow CPR Breakdown below Bottom Central Pivot {cpr.CprBottom:F0}.";
                }

                bool optionsAligned = options.OptionsSentimentScore <= -10 || options.PcrAnalysis.PcrOi <= 1.0m;
                var reasons = new List<SignalReasonDto>
                {
                    new() { Category = "PriceAction", ScoreContribution = levelScore, Description = levelDescription }
                };

                decimal score = ScoreBreakoutConfirmations(
                    levelScore,
                    observedRvol,
                    adx,
                    optionsAligned,
                    $"Options flow confirms breakdown: PCR {options.PcrAnalysis.PcrOi:F2}.",
                    "Strong breakdown expansion",
                    reasons);

                result.BearishScore = score;
                if (score >= 65m)
                {
                    ApplyTriggeredResult(result, false, score, reasons, breakLevel - spot, profile);
                    return result;
                }
            }
        }

        return result;
    }

    private static bool IsBullishBreach(decimal candle5mClose, decimal spot, decimal level, decimal maxDistance, bool inclusive)
    {
        if (level <= 0m) return false;
        bool breached = inclusive ? (candle5mClose >= level && spot >= level) : (candle5mClose > level && spot > level);
        return breached && (spot - level) <= maxDistance;
    }

    private static bool IsBearishBreach(decimal candle5mClose, decimal spot, decimal level, decimal maxDistance, bool inclusive)
    {
        if (level <= 0m) return false;
        bool breached = inclusive ? (candle5mClose <= level && spot <= level) : (candle5mClose < level && spot < level);
        return breached && (level - spot) <= maxDistance;
    }

    private static decimal ScoreBreakoutConfirmations(
        decimal baseScore,
        decimal? observedRvol,
        decimal adx,
        bool optionsAligned,
        string optionsReason,
        string adxLabel,
        List<SignalReasonDto> reasons)
    {
        decimal score = baseScore;

        if (observedRvol.HasValue)
        {
            if (observedRvol.Value >= 1.3m)
            {
                score += 25m;
                reasons.Add(new SignalReasonDto { Category = "VolumeBreadth", ScoreContribution = 25m, Description = $"Institutional volume surge: RVol {observedRvol.Value:F1}x above 20-period average." });
            }
            else if (observedRvol.Value >= 1.0m)
            {
                score += 15m;
                reasons.Add(new SignalReasonDto { Category = "VolumeBreadth", ScoreContribution = 15m, Description = $"Volume confirmation: RVol {observedRvol.Value:F1}x." });
            }
        }
        else
        {
            reasons.Add(new SignalReasonDto { Category = "VolumeBreadth", ScoreContribution = 0m, Description = "Zero-volume index feed: evaluating breakout on price level breach, ADX momentum, and OI flow." });
        }

        if (adx >= 22m)
        {
            score += 20m;
            reasons.Add(new SignalReasonDto { Category = "Momentum", ScoreContribution = 20m, Description = $"{adxLabel}: ADX at {adx:F1}." });
        }

        if (optionsAligned)
        {
            score += 20m;
            reasons.Add(new SignalReasonDto { Category = "OptionChain", ScoreContribution = 20m, Description = optionsReason });
        }

        return score;
    }

    private static void ApplyTriggeredResult(
        StrategyEvaluationResult result,
        bool isBullish,
        decimal score,
        List<SignalReasonDto> reasons,
        decimal distancePastLevel,
        IndexProfile profile)
    {
        result.HasSignal = true;
        result.Direction = isBullish
            ? (score >= 80m ? SignalDirection.StrongBuyCe : SignalDirection.BuyCe)
            : (score >= 80m ? SignalDirection.StrongBuyPe : SignalDirection.BuyPe);
        result.Confidence = score;
        result.Reasons = reasons;

        decimal riskDistance = Math.Clamp(
            distancePastLevel + (profile.StrikeInterval * 0.4m),
            profile.MinSlUnderlyingPoints,
            profile.VwapOverExtendedPoints * 1.5m);
        result.StopLossUnderlyingDistance = Math.Round(riskDistance, 1);
        result.Target1UnderlyingDistance = Math.Round(riskDistance * 2m, 1);
        result.Target2UnderlyingDistance = Math.Round(riskDistance * 3m, 1);
    }
}
