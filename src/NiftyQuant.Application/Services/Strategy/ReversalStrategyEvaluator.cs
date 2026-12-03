using NiftyQuant.Application.Common.Interfaces;
using NiftyQuant.Application.Common.Models.Strategy;
using NiftyQuant.Domain.Enums;

namespace NiftyQuant.Application.Services.Strategy;

public class ReversalStrategyEvaluator : IStrategyEvaluator
{
    public StrategyFamily Family => StrategyFamily.Reversal;

    public StrategyEvaluationResult Evaluate(StrategyAnalysisContext context, MarketRegimeResult regime)
    {
        var result = new StrategyEvaluationResult
        {
            StrategyFamily = Family,
            HasSignal = false,
            Direction = SignalDirection.Wait
        };

        // Strict VETO: Reversals must never fade a strong trend or high volatility
        if (!regime.ReversalAllowed)
        {
            return result;
        }

        var spot = context.CurrentPrice;
        var mtf = context.MultiTimeframeState;
        var snap15m = mtf.Timeframe15m;
        var snap5m = mtf.Timeframe5m;
        var options = context.OptionsReport;
        var levels = options.KeyLevels;
        var cpr = mtf.DailyCpr;
        var profile = Domain.Entities.IndexRegistry.GetProfile(context.UnderlyingKey);

        if (snap5m == null) return result;

        decimal supportTolerance = Math.Max(20m, profile.Ema21TolerancePoints * 1.25m);

        // Waterfall / knife-catching protection: do not fade a bearish 15m Supertrend unless 5m EMA9 is reclaimed
        bool isActiveBearWaterfall = snap15m != null &&
                                     snap15m.SupertrendIsBullish == false &&
                                     snap5m.Ema9.HasValue &&
                                     spot < snap5m.Ema9.Value;

        // 1. Bullish Mean Reversion (Buy CE at extreme support)
        bool atMajorPutSupport = levels.MajorPutSupport > 0m && Math.Abs(spot - levels.MajorPutSupport) <= supportTolerance;
        bool atLowerBollinger = snap5m.BollingerLower.HasValue && spot <= snap5m.BollingerLower.Value + (supportTolerance * 0.6m);
        bool atS1OrS2 = cpr != null && (Math.Abs(spot - cpr.S1) <= supportTolerance || Math.Abs(spot - cpr.S2) <= supportTolerance);
        bool isOversoldRsi = snap5m.Rsi14.HasValue && snap5m.Rsi14.Value <= 35m;
        bool isOversoldPcr = options.PcrAnalysis.PcrOi <= 0.75m;

        if (!isActiveBearWaterfall && (atMajorPutSupport || atLowerBollinger || atS1OrS2) && (isOversoldRsi || isOversoldPcr))
        {
            decimal score = 0m;
            var reasons = new List<SignalReasonDto>();

            score += 30m;
            reasons.Add(new SignalReasonDto { Category = "PriceAction", ScoreContribution = 30m, Description = $"Price is at major support floor (Put Support {levels.MajorPutSupport:F0} / S1 Pivot)." });

            if (isOversoldRsi)
            {
                score += 25m;
                reasons.Add(new SignalReasonDto { Category = "Momentum", ScoreContribution = 25m, Description = $"5m RSI oversold at {snap5m.Rsi14!.Value:F1} signaling seller exhaustion." });
            }

            if (isOversoldPcr)
            {
                score += 25m;
                reasons.Add(new SignalReasonDto { Category = "OptionChain", ScoreContribution = 25m, Description = $"Extreme oversold Put-Call Ratio {options.PcrAnalysis.PcrOi:F2} ripe for mean reversion." });
            }

            result.BullishScore = score;
            if (score >= 65m)
            {
                result.HasSignal = true;
                result.Direction = SignalDirection.BuyCe;
                result.Confidence = score;
                result.Reasons = reasons;

                // Stop loss below nearby support extreme (ignore distant OI walls > 2x overextended distance)
                decimal nearbyPutSupport = levels.MajorPutSupport > 0m && (spot - levels.MajorPutSupport) <= (profile.VwapOverExtendedPoints * 2m)
                    ? levels.MajorPutSupport
                    : spot - profile.SlBaseDefaultPoints;
                decimal supportBase = Math.Min(nearbyPutSupport, snap5m.BollingerLower ?? spot - profile.SlBaseDefaultPoints);
                decimal riskDistance = Math.Clamp((spot - supportBase) + (profile.StrikeInterval * 0.3m), profile.MinSlUnderlyingPoints, profile.VwapOverExtendedPoints * 1.5m);
                result.StopLossUnderlyingDistance = Math.Round(riskDistance, 1);
                result.Target1UnderlyingDistance = Math.Round(riskDistance * 2m, 1);
                result.Target2UnderlyingDistance = Math.Round(riskDistance * 3m, 1);
                return result;
            }
        }

        // Parabolic rally protection: do not fade a bullish 15m Supertrend unless 5m EMA9 is lost
        bool isActiveBullParabolic = snap15m != null &&
                                     snap15m.SupertrendIsBullish == true &&
                                     snap5m.Ema9.HasValue &&
                                     spot > snap5m.Ema9.Value;

        // 2. Bearish Mean Reversion (Buy PE at extreme resistance)
        bool atMajorCallResistance = levels.MajorCallResistance > 0m && Math.Abs(spot - levels.MajorCallResistance) <= supportTolerance;
        bool atUpperBollinger = snap5m.BollingerUpper.HasValue && spot >= snap5m.BollingerUpper.Value - (supportTolerance * 0.6m);
        bool atR1OrR2 = cpr != null && (Math.Abs(spot - cpr.R1) <= supportTolerance || Math.Abs(spot - cpr.R2) <= supportTolerance);
        bool isOverboughtRsi = snap5m.Rsi14.HasValue && snap5m.Rsi14.Value >= 65m;
        bool isOverboughtPcr = options.PcrAnalysis.PcrOi >= 1.35m;

        if (!isActiveBullParabolic && (atMajorCallResistance || atUpperBollinger || atR1OrR2) && (isOverboughtRsi || isOverboughtPcr))
        {
            decimal score = 0m;
            var reasons = new List<SignalReasonDto>();

            score += 30m;
            reasons.Add(new SignalReasonDto { Category = "PriceAction", ScoreContribution = 30m, Description = $"Price is at major resistance ceiling (Call Resistance {levels.MajorCallResistance:F0} / R1 Pivot)." });

            if (isOverboughtRsi)
            {
                score += 25m;
                reasons.Add(new SignalReasonDto { Category = "Momentum", ScoreContribution = 25m, Description = $"5m RSI overbought at {snap5m.Rsi14!.Value:F1} signaling buyer exhaustion." });
            }

            if (isOverboughtPcr)
            {
                score += 25m;
                reasons.Add(new SignalReasonDto { Category = "OptionChain", ScoreContribution = 25m, Description = $"Extreme overbought Put-Call Ratio {options.PcrAnalysis.PcrOi:F2} ripe for mean reversion." });
            }

            result.BearishScore = score;
            if (score >= 65m)
            {
                result.HasSignal = true;
                result.Direction = SignalDirection.BuyPe;
                result.Confidence = score;
                result.Reasons = reasons;

                decimal nearbyCallResist = levels.MajorCallResistance > 0m && (levels.MajorCallResistance - spot) <= (profile.VwapOverExtendedPoints * 2m)
                    ? levels.MajorCallResistance
                    : spot + profile.SlBaseDefaultPoints;
                decimal resistBase = Math.Max(nearbyCallResist, snap5m.BollingerUpper ?? spot + profile.SlBaseDefaultPoints);
                decimal riskDistance = Math.Clamp((resistBase - spot) + (profile.StrikeInterval * 0.3m), profile.MinSlUnderlyingPoints, profile.VwapOverExtendedPoints * 1.5m);
                result.StopLossUnderlyingDistance = Math.Round(riskDistance, 1);
                result.Target1UnderlyingDistance = Math.Round(riskDistance * 2m, 1);
                result.Target2UnderlyingDistance = Math.Round(riskDistance * 3m, 1);
                return result;
            }
        }

        return result;
    }
}
