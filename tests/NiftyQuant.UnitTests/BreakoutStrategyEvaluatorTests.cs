using FluentAssertions;
using NiftyQuant.Application.Common.Models.Indicators;
using NiftyQuant.Application.Common.Models.Options;
using NiftyQuant.Application.Common.Models.Strategy;
using NiftyQuant.Application.Services.Strategy;
using NiftyQuant.Domain.Enums;
using Xunit;

namespace NiftyQuant.UnitTests;

public class BreakoutStrategyEvaluatorTests
{
    private readonly BreakoutStrategyEvaluator _evaluator = new();

    [Fact]
    public void Evaluate_WhenBreaksCallResistanceWithVolumeSurge_GeneratesBuyCe()
    {
        // Arrange
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 24210m,
            PreviousDayHigh = 24180m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe5m = new IndicatorSnapshotDto
                {
                    RelativeVolume = 1.6m // Institutional surge
                },
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Adx14 = 26m
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                KeyLevels = new SupportResistanceLevelsDto
                {
                    MajorCallResistance = 24200m // Breached!
                },
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 1.15m },
                OptionsSentimentScore = 25
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeTrue();
        result.Direction.Should().BeOneOf(SignalDirection.BuyCe, SignalDirection.StrongBuyCe);
        result.BullishScore.Should().BeGreaterThanOrEqualTo(65m);
        result.Reasons.Should().Contain(r => r.Category == "PriceAction");
        result.Reasons.Should().Contain(r => r.Category == "VolumeBreadth");
    }

    [Fact]
    public void Evaluate_WhenBreaksPutFloorWithVolumeSurge_GeneratesBuyPe()
    {
        // Arrange
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBearish,
            TrendAllowedBearish = true
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 23790m,
            PreviousDayLow = 23820m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe5m = new IndicatorSnapshotDto
                {
                    RelativeVolume = 1.5m
                },
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Adx14 = 25m
                }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                KeyLevels = new SupportResistanceLevelsDto
                {
                    MajorPutSupport = 23800m // Breakdown below put floor!
                },
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 0.60m },
                OptionsSentimentScore = -25
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeTrue();
        result.Direction.Should().BeOneOf(SignalDirection.BuyPe, SignalDirection.StrongBuyPe);
        result.BearishScore.Should().BeGreaterThanOrEqualTo(65m);
    }

    [Fact]
    public void Evaluate_WhenHighVolatilityRegime_VetoesBreakouts()
    {
        // Arrange
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.HighVolatility
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 24210m,
            PreviousDayHigh = 24200m
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse();
        result.Direction.Should().Be(SignalDirection.Wait);
    }

    [Fact]
    public void Evaluate_WhenSidewaysRegime_VetoesBreakouts()
    {
        // Arrange: Market in sideways regime must never fire breakout signals
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.Sideways,
            TrendAllowedBullish = false,
            TrendAllowedBearish = false
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 24210m,
            PreviousDayHigh = 24200m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe5m = new IndicatorSnapshotDto { RelativeVolume = 1.5m }
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse();
        result.Direction.Should().Be(SignalDirection.Wait);
    }

    [Fact]
    public void Evaluate_WhenTransitionalRegime_VetoesBreakouts()
    {
        // Arrange: Market in transitional regime must not fire breakout signals
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.Transitional,
            TrendAllowedBullish = false,
            TrendAllowedBearish = false
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 23790m,
            PreviousDayLow = 23800m
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse();
        result.Direction.Should().Be(SignalDirection.Wait);
    }

    [Fact]
    public void Evaluate_WhenRelativeVolumeBelowMinimum_VetoesBreakouts()
    {
        // Arrange: Strong bullish regime but volume is retail drift (RVol < 1.1x)
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true
        };

        var context = new StrategyAnalysisContext
        {
            CurrentPrice = 24210m,
            PreviousDayHigh = 24200m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe5m = new IndicatorSnapshotDto { RelativeVolume = 0.9m }
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse();
        result.Direction.Should().Be(SignalDirection.Wait);
    }

    [Fact]
    public void Evaluate_WhenSpotIndexHasNullRelativeVolumeAndBreaksNarrowCpr_GeneratesBuyCe()
    {
        // Arrange: Spot index feeds report zero volume (RelativeVolume == null)
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true
        };

        var context = new StrategyAnalysisContext
        {
            UnderlyingKey = "NSE_INDEX|Nifty 50",
            CurrentPrice = 25700m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe5m = new IndicatorSnapshotDto
                {
                    ClosePrice = 25695m,
                    RelativeVolume = null
                },
                Timeframe15m = new IndicatorSnapshotDto
                {
                    Adx14 = 24m
                },
                DailyCpr = new CprResult(
                    Pivot: 25672.5m,
                    BottomCentral: 25670m,
                    TopCentral: 25675m,
                    CprTop: 25675m,
                    CprBottom: 25670m,
                    CprWidth: 5m,
                    CprWidthPercent: 0.02m,
                    IsNarrowCpr: true,
                    R1: 25810m, S1: 25533m, R2: 25950m, S2: 25396m, R3: 26087m, S3: 25256m)
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                KeyLevels = new SupportResistanceLevelsDto(),
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 1.12m },
                OptionsSentimentScore = 20
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeTrue();
        result.Direction.Should().Be(SignalDirection.BuyCe);
        result.BullishScore.Should().Be(65m);
    }

    [Fact]
    public void Evaluate_WhenSpotIndexHasNullRelativeVolumeWithoutOptionsConfirmation_DoesNotTrigger()
    {
        // Arrange: Zero-volume Narrow CPR breakout must still require options-chain confirmation
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true
        };

        var context = new StrategyAnalysisContext
        {
            UnderlyingKey = "NSE_INDEX|Nifty 50",
            CurrentPrice = 25700m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe5m = new IndicatorSnapshotDto { ClosePrice = 25695m, RelativeVolume = null },
                Timeframe15m = new IndicatorSnapshotDto { Adx14 = 24m },
                DailyCpr = new CprResult(
                    Pivot: 25672.5m,
                    BottomCentral: 25670m,
                    TopCentral: 25675m,
                    CprTop: 25675m,
                    CprBottom: 25670m,
                    CprWidth: 5m,
                    CprWidthPercent: 0.02m,
                    IsNarrowCpr: true,
                    R1: 25810m, S1: 25533m, R2: 25950m, S2: 25396m, R3: 26087m, S3: 25256m)
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                KeyLevels = new SupportResistanceLevelsDto(),
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 0.85m },
                OptionsSentimentScore = 0
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse();
        result.Direction.Should().Be(SignalDirection.Wait);
        result.BullishScore.Should().Be(45m);
    }

    [Fact]
    public void Evaluate_WhenSensexBreaksCallWallBeyondNiftyPointWindow_UsesSensexProfile()
    {
        // Arrange: 90 pts past Call Wall exceeds NIFTY's 55-pt cap but fits SENSEX's 220-pt profile
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true
        };

        var context = new StrategyAnalysisContext
        {
            UnderlyingKey = "BSE_INDEX|SENSEX",
            CurrentPrice = 84090m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe5m = new IndicatorSnapshotDto { ClosePrice = 84060m, RelativeVolume = null },
                Timeframe15m = new IndicatorSnapshotDto { Adx14 = 25m }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                KeyLevels = new SupportResistanceLevelsDto { MajorCallResistance = 84000m },
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 1.15m },
                OptionsSentimentScore = 15
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeTrue();
        result.Direction.Should().Be(SignalDirection.BuyCe);
        result.BullishScore.Should().Be(75m);
        result.StopLossUnderlyingDistance.Should().Be(130m);
    }

    [Fact]
    public void Evaluate_WhenLiveSpotFallsBackBelowBreakoutLevel_DoesNotTrigger()
    {
        // Arrange: 5m candle closed above PDH, but live spot pulled back below PDH
        var regime = new MarketRegimeResult
        {
            Regime = MarketRegimeType.StrongBullish,
            TrendAllowedBullish = true
        };

        var context = new StrategyAnalysisContext
        {
            UnderlyingKey = "NSE_INDEX|Nifty 50",
            CurrentPrice = 24185m,
            PreviousDayHigh = 24200m,
            MultiTimeframeState = new MultiTimeframeIndicatorState
            {
                Timeframe5m = new IndicatorSnapshotDto { ClosePrice = 24205m, RelativeVolume = 1.5m },
                Timeframe15m = new IndicatorSnapshotDto { Adx14 = 26m }
            },
            OptionsReport = new OptionsIntelligenceReportDto
            {
                KeyLevels = new SupportResistanceLevelsDto(),
                PcrAnalysis = new PcrAnalysisDto { PcrOi = 1.2m },
                OptionsSentimentScore = 20
            }
        };

        // Act
        var result = _evaluator.Evaluate(context, regime);

        // Assert
        result.HasSignal.Should().BeFalse();
        result.Direction.Should().Be(SignalDirection.Wait);
    }
}
