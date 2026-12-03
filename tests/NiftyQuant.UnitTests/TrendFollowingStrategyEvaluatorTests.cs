using FluentAssertions;
using NiftyQuant.Application.Common.Models.Indicators;
using NiftyQuant.Application.Common.Models.Options;
using NiftyQuant.Application.Common.Models.Strategy;
using NiftyQuant.Application.Services.Strategy;
using NiftyQuant.Domain.Enums;
using Xunit;

namespace NiftyQuant.UnitTests;

public class TrendFollowingStrategyEvaluatorTests
{
    private readonly TrendFollowingStrategyEvaluator _evaluator = new();

    [Fact]
    public void Evaluate_WhenBullishConditionsAlign_GeneratesBuyCeSignalWithStopsAndTargets()
    {
        // Arrange
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true,
            TrendAllowedBearish = false
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 24100m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Ema9 = 24080m,
                    Ema21 = 24020m,
                    SupertrendIsBullish = true,
                    Adx14 = 28m
                },
                Timeframe5m = new IndicatorSnapshotDto
                {
                    Ema9 = 24090m,
                    Ema21 = 24050m,
                    Vwap = 24060m,
                    SupertrendIsBullish = true,
                    Rsi14 = 60m // Bullish momentum zone
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                OptionsSentimentScore = 40, // Strong bullish sentiment
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 1.25m }
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeTrue();
        result.Direction.Should().BeOneOf(SignalDirection.BuyCe, SignalDirection.StrongBuyCe);
        result.BullishScore.Should().BeGreaterThanOrEqualTo(65m);
        result.StopLossUnderlyingDistance.Should().BeGreaterThanOrEqualTo(20m);
        result.Target1UnderlyingDistance.Should().Be(result.StopLossUnderlyingDistance * 2m);
        result.Target2UnderlyingDistance.Should().Be(result.StopLossUnderlyingDistance * 3m);
        result.Reasons.Should().NotBeEmpty();
    }

    [Fact]
    public void Evaluate_WhenBearishConditionsAlign_GeneratesBuyPeSignal()
    {
        // Arrange
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBearish,
            TrendAllowedBullish = false,
            TrendAllowedBearish = true
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 23900m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Ema9 = 23920m,
                    Ema21 = 23980m,
                    SupertrendIsBullish = false,
                    Adx14 = 30m
                },
                Timeframe5m = new IndicatorSnapshotDto
                {
                    Ema9 = 23890m,
                    Ema21 = 23940m,
                    Vwap = 23950m,
                    SupertrendIsBullish = false,
                    Rsi14 = 40m // Bearish momentum zone
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                OptionsSentimentScore = -40, // Bearish sentiment
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 0.65m }
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeTrue();
        result.Direction.Should().BeOneOf(SignalDirection.BuyPe, SignalDirection.StrongBuyPe);
        result.BearishScore.Should().BeGreaterThanOrEqualTo(65m);
        result.StopLossUnderlyingDistance.Should().BeGreaterThanOrEqualTo(20m);
        result.Target1UnderlyingDistance.Should().Be(result.StopLossUnderlyingDistance * 2m);
    }

    [Fact]
    public void Evaluate_WhenRegimeDisallowsBullishAndBearish_ReturnsWait()
    {
        // Arrange
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.Sideways,
            TrendAllowedBullish = false,
            TrendAllowedBearish = false
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 24000m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto { Ema9 = 24005m, Ema21 = 24000m },
                Timeframe5m = new IndicatorSnapshotDto { Ema9 = 24002m, Ema21 = 24000m }
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse();
        result.Direction.Should().Be(SignalDirection.Wait);
    }

    [Fact]
    public void Evaluate_WhenBullishOverExtendedAboveVwap_AppliesNoChasePenaltyAndRejectsTrade()
    {
        // Simulates an over-extended breakout chasing at day high (e.g. today's 10:48 AM pattern)
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true,
            TrendAllowedBearish = false
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 25917m, // 80 points above VWAP
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Ema9 = 25860m,
                    Ema21 = 25820m,
                    SupertrendIsBullish = true
                },
                Timeframe5m = new IndicatorSnapshotDto
                {
                    Ema9 = 25890m,
                    Ema21 = 25850m,
                    Vwap = 25837m, // 80 points below spot (over-extended)
                    SupertrendIsBullish = true,
                    Rsi14 = 67.6m // Overbought exhaustion
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                OptionsSentimentScore = 28,
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 0.94m } // Heavy call resistance (< 0.95)
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse("engine must not chase extended moves at the day's highs with call resistance");
        result.Reasons.Should().Contain(r => r.Description.Contains("No-Chase Warning"));
        result.Reasons.Should().Contain(r => r.Description.Contains("Overbought Exhaustion"));
        result.Reasons.Should().Contain(r => r.Description.Contains("Heavy Call Writing Resistance"));
    }

    [Fact]
    public void Evaluate_WhenBearishOverExtendedBelowVwap_AppliesNoChasePenaltyAndRejectsTrade()
    {
        // Simulates an over-dumped PE chase at day low (e.g. today's 09:25 AM pattern)
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBearish,
            TrendAllowedBullish = false,
            TrendAllowedBearish = true
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 25733m, // 67 points below VWAP
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Ema9 = 25780m,
                    Ema21 = 25820m,
                    SupertrendIsBullish = false
                },
                Timeframe5m = new IndicatorSnapshotDto
                {
                    Ema9 = 25760m,
                    Ema21 = 25790m,
                    Vwap = 25800m, // 67 points above spot (over-dumped)
                    SupertrendIsBullish = false,
                    Rsi14 = 31m // Oversold exhaustion
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                OptionsSentimentScore = -20,
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 1.08m } // Put floor support (> 1.05)
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse("engine must not dump into puts at day lows near put support");
        result.Reasons.Should().Contain(r => r.Description.Contains("No-Chase Warning"));
        result.Reasons.Should().Contain(r => r.Description.Contains("Oversold Exhaustion"));
        result.Reasons.Should().Contain(r => r.Description.Contains("Heavy Put Writing Support"));
    }

    [Fact]
    public void Evaluate_BankNiftyBullishPullback_AppliesBankNiftyThresholdsAndTriggersBuyCe()
    {
        // Bank Nifty spot = 52,280, VWAP = 52,200 (80 points away)
        // In Nifty, 80 pts would be overextended. In Bank Nifty, 80 pts is an optimal pullback (<= 85 pts)!
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true,
            TrendAllowedBearish = false
        };

        var context = new StrategyAnalysisContext
        {
            UnderlyingKey = "NSE_INDEX|Nifty Bank",
            CurrentPrice = 52280m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Ema9 = 52200m,
                    Ema21 = 52050m,
                    SupertrendIsBullish = true
                },
                Timeframe5m = new IndicatorSnapshotDto
                {
                    Ema9 = 52250m,
                    Ema21 = 52180m,
                    Vwap = 52200m, // 80 points below spot (well within Bank Nifty 85 pt pullback tolerance)
                    SupertrendIsBullish = true,
                    Rsi14 = 58m // Optimal bullish momentum zone
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                OptionsSentimentScore = 35,
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 1.20m }
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeTrue("80 point distance is an optimal pullback for Bank Nifty");
        result.Direction.Should().BeOneOf(SignalDirection.BuyCe, SignalDirection.StrongBuyCe);
        result.Reasons.Should().Contain(r => r.Description.Contains("Optimal Entry") && r.Description.Contains("Bank Nifty"));
    }

    [Fact]
    public void Evaluate_BankNiftyOverExtended_RejectsBuyCe()
    {
        // Bank Nifty spot = 52,400, VWAP = 52,200 (200 points away - exceeds 140 pt max)
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true,
            TrendAllowedBearish = false
        };

        var context = new StrategyAnalysisContext
        {
            UnderlyingKey = "NSE_INDEX|Nifty Bank",
            CurrentPrice = 52400m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Ema9 = 52200m,
                    Ema21 = 52050m,
                    SupertrendIsBullish = true
                },
                Timeframe5m = new IndicatorSnapshotDto
                {
                    Ema9 = 52250m,
                    Ema21 = 52180m,
                    Vwap = 52200m, // 200 points below spot (overextended for Bank Nifty)
                    SupertrendIsBullish = true,
                    Rsi14 = 68m // Overbought exhaustion
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                OptionsSentimentScore = 20,
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 0.92m }
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse();
        result.Reasons.Should().Contain(r => r.Description.Contains("No-Chase Warning") && r.Description.Contains("Bank Nifty"));
    }

    [Fact]
    public void Evaluate_WhenSpotIsAboveVwapAnd5mSupertrendIsBullish_RejectsBearishPutEntry()
    {
        // Regression test for 02-Dec-2026 Sensex PE loss: 15m EMA & PCR were bearish,
        // but spot had already reclaimed VWAP and 5m Supertrend was not bearish.
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBearish,
            TrendAllowedBullish = false,
            TrendAllowedBearish = true
        };

        var context = new StrategyAnalysisContext
        {
            UnderlyingKey = "BSE_INDEX|SENSEX",
            CurrentPrice = 83497.2m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Ema9 = 83520m,
                    Ema21 = 83600m,
                    SupertrendIsBullish = false,
                    Adx14 = 28m
                },
                Timeframe5m = new IndicatorSnapshotDto
                {
                    Ema9 = 83470m,
                    Ema21 = 83480m,
                    Vwap = 83453.5m, // Spot is ABOVE VWAP
                    SupertrendIsBullish = true, // 5m flipped bullish
                    Rsi14 = 49.0m
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                OptionsSentimentScore = -25,
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 0.76m }
            }
        };

        var result = _evaluator.Evaluate(context, regime);

        result.HasSignal.Should().BeFalse("must not buy PE when spot has reclaimed VWAP and 5m Supertrend is bullish");
        result.Direction.Should().Be(SignalDirection.Wait);
        result.Reasons.Should().Contain(r => r.Description.Contains("VWAP support blocks PE trend entry"));
    }

    [Fact]
    public void Evaluate_WhenOverExtendedBelowVwapDespiteHighBaseScore_HardBlocksNoChaseTrade()
    {
        // Regression test for 03-Dec-2026 10:06 AM NIFTY 25700 PE loss:
        // Base score was 85 (15m EMA +25, MTF ST +20, RSI 43.5 +15, PCR 0.70 +25),
        // but Spot was 83.4 pts below VWAP (max 55 pts) and must NOT trigger BuyPe.
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBearish,
            TrendAllowedBullish = false,
            TrendAllowedBearish = true
        };

        var context = new StrategyAnalysisContext
        {
            UnderlyingKey = "NSE_INDEX|Nifty 50",
            CurrentPrice = 25612.5m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Ema9 = 25680m,
                    Ema21 = 25750m,
                    SupertrendIsBullish = false,
                    Adx14 = 28m
                },
                Timeframe5m = new IndicatorSnapshotDto
                {
                    Ema9 = 25640m,
                    Ema21 = 25680m,
                    Vwap = 25695.9m, // 83.4 pts above spot -> Over-Extended
                    SupertrendIsBullish = false,
                    Rsi14 = 43.5m
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                OptionsSentimentScore = -25,
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 0.70m }
            }
        };

        var result = _evaluator.Evaluate(context, regime);

        result.HasSignal.Should().BeFalse("No-Chase Warning must hard-block entries far below VWAP");
        result.Direction.Should().Be(SignalDirection.Wait);
        result.Reasons.Should().Contain(r => r.Description.Contains("No-Chase Warning"));
    }
}
