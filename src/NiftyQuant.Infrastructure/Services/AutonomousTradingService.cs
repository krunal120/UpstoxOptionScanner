using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Options;
using NiftyQuant.Application.Common.Interfaces;
using NiftyQuant.Application.Common.Models.Indicators;
using NiftyQuant.Application.Common.Models.Options;
using NiftyQuant.Application.Common.Models.PaperTrading;
using NiftyQuant.Application.Common.Models.Strategy;
using NiftyQuant.Application.Common.Options;
using NiftyQuant.Domain.Entities;
using NiftyQuant.Domain.Enums;
using NiftyQuant.Infrastructure.Persistence;

namespace NiftyQuant.Infrastructure.Services;

public class AutonomousTradingService : BackgroundService, IAutonomousTradingService
{
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly IStrategyEngine _strategyEngine;
    private readonly IPaperTradingEngine _paperEngine;
    private readonly IRiskManagementService _riskService;
    private readonly IOptionChainSnapshotEngine _snapshotEngine;
    private readonly ICandleAggregationEngine _candleEngine;
    private readonly ITechnicalIndicatorService _indicatorService;
    private readonly IOptionsIntelligenceService _optionsIntelligence;
    private readonly IUpstoxClient _upstoxClient;
    private readonly ISubscriptionManager _subscriptionManager;
    private readonly IMegaBullService _megaBullService;
    private readonly RiskOptions _riskOptions;
    private readonly ILogger<AutonomousTradingService> _logger;
    private readonly TimeZoneInfo _istZone;

    private DateTime _lastSquareOffDate = DateTime.MinValue;
    private DateTime _lastStrategyEvaluationTime = DateTime.MinValue;
    private DateTime? _lastExecutionTime;
    private int _totalOrdersPunchedToday = 0;
    private int _totalOrdersExitedToday = 0;
    private string? _lastSkipOrVetoReason;
    private DateTime? _lastSkipOrVetoTimeUtc;
    private readonly SemaphoreSlim _orderExecutionLock = new(1, 1);
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, DateTime> _reEntryCooldowns = new(StringComparer.OrdinalIgnoreCase);

    public bool IsEnabled { get; set; } = true;
    public string ExecutionMode { get; set; } = "Paper";
    public decimal MinConfidenceThreshold { get; set; } = 65.0m;
    public bool IsMarketHoursOnly { get; set; } = false;

    public AutonomousTradingService(
        IServiceScopeFactory scopeFactory,
        IStrategyEngine strategyEngine,
        IPaperTradingEngine paperEngine,
        IRiskManagementService riskService,
        IOptionChainSnapshotEngine snapshotEngine,
        ICandleAggregationEngine candleEngine,
        ITechnicalIndicatorService indicatorService,
        IOptionsIntelligenceService optionsIntelligence,
        IUpstoxClient upstoxClient,
        ISubscriptionManager subscriptionManager,
        IMegaBullService megaBullService,
        IOptions<RiskOptions> riskOptions,
        ILogger<AutonomousTradingService> logger)
    {
        _scopeFactory = scopeFactory;
        _strategyEngine = strategyEngine;
        _paperEngine = paperEngine;
        _riskService = riskService;
        _snapshotEngine = snapshotEngine;
        _candleEngine = candleEngine;
        _indicatorService = indicatorService;
        _optionsIntelligence = optionsIntelligence;
        _upstoxClient = upstoxClient;
        _subscriptionManager = subscriptionManager;
        _megaBullService = megaBullService;
        _riskOptions = riskOptions.Value;
        _logger = logger;
        _istZone = ResolveIstTimeZone();
    }

    public override Task StartAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("AutonomousTradingService starting... Mode={Mode}, AutoTrading={Enabled}, MinConfidence={Conf}%",
            ExecutionMode, IsEnabled, MinConfidenceThreshold);

        _strategyEngine.OnSignalGenerated += HandleStrategySignalAsync;
        _paperEngine.OnPositionClosed += HandlePositionClosedAsync;

        return base.StartAsync(cancellationToken);
    }

    public override Task StopAsync(CancellationToken cancellationToken)
    {
        _logger.LogInformation("AutonomousTradingService stopping...");

        _strategyEngine.OnSignalGenerated -= HandleStrategySignalAsync;
        _paperEngine.OnPositionClosed -= HandlePositionClosedAsync;

        return base.StopAsync(cancellationToken);
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("AutonomousTradingService execution loop active.");

        while (!stoppingToken.IsCancellationRequested)
        {
            try
            {
                if (IsEnabled)
                {
                    var istNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _istZone);

                    // 1. Check Intraday Auto Square-off at 15:15 IST
                    await CheckIntradaySquareOffAsync(istNow, stoppingToken);

                    // 2. Monitor Open Positions (SL, Target, Trailing SL)
                    await MonitorOpenPositionsAsync(stoppingToken);

                    // 3. Periodic Strategy Evaluation (every 15 seconds)
                    if (DateTime.UtcNow - _lastStrategyEvaluationTime >= TimeSpan.FromSeconds(15))
                    {
                        _lastStrategyEvaluationTime = DateTime.UtcNow;
                        await TriggerAutonomousEvaluationAsync(stoppingToken);
                    }
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error in AutonomousTradingService loop");
            }

            await Task.Delay(3000, stoppingToken);
        }
    }

    private async Task HandleStrategySignalAsync(StrategySignal signal)
    {
        if (!IsEnabled)
        {
            _logger.LogDebug("Auto-trading is paused; ignoring incoming signal {SignalId}", signal.Id);
            return;
        }

        if (signal.IsExecuted) return;

        bool isBuyCe = signal.Direction == SignalDirection.BuyCe || signal.Direction == SignalDirection.StrongBuyCe;
        bool isBuyPe = signal.Direction == SignalDirection.BuyPe || signal.Direction == SignalDirection.StrongBuyPe;

        if (!isBuyCe && !isBuyPe) return;

        if (signal.Confidence < MinConfidenceThreshold)
        {
            _logger.LogInformation("[AUTO-TRADER] Signal {Direction} confidence {Conf}% below threshold {Min}%. Skipping.",
                signal.Direction, signal.Confidence, MinConfidenceThreshold);
            return;
        }

        if (IsMarketHoursOnly && !IsTradingHours())
        {
            _logger.LogInformation("[AUTO-TRADER] Outside market hours (09:30 - 15:10 IST). Skipping execution.");
            return;
        }

        var signalProfile = IndexRegistry.GetProfile(signal.UnderlyingKey);

        // Expiry Validation: Strictly trade CURRENT active weekly expiry only (no previous/expired, no next/distant expiries)
        var todayUtc = DateTime.UtcNow.Date;
        if (signal.SelectedExpiry.Date < todayUtc)
        {
            RecordSkipOrVeto($"[{signalProfile.Symbol}] Past expiry veto: {signal.SelectedInstrumentKey} ({signal.SelectedExpiry:dd-MMM-yyyy})");
            _logger.LogWarning("[AUTO-TRADER EXPIRY VETO] Rejected order for {Symbol}: Expiry {Exp:dd-MMM-yyyy} is in the past.",
                signal.SelectedInstrumentKey, signal.SelectedExpiry);
            return;
        }

        // Re-Entry Cooldown Validation: Enforce 15-minute lockout after position close to eliminate churn/whipsaws
        if (!string.IsNullOrWhiteSpace(signal.SelectedInstrumentKey) &&
            _reEntryCooldowns.TryGetValue(signal.SelectedInstrumentKey, out var cooldownExpiry) &&
            DateTime.UtcNow < cooldownExpiry)
        {
            var remaining = (cooldownExpiry - DateTime.UtcNow).TotalMinutes;
            RecordSkipOrVeto($"[{signalProfile.Symbol}] Contract cooldown ({remaining:F1}m left): {signal.SelectedInstrumentKey}");
            _logger.LogWarning("[AUTO-TRADER RE-ENTRY COOLDOWN VETO] Rejected {Direction} for {Symbol}: Cooldown active for another {Mins:F1} minutes following recent exit.",
                signal.Direction, signal.SelectedInstrumentKey, remaining);
            return;
        }

        var dirStrikeKey = $"{signalProfile.UnderlyingKey}_{signal.SelectedOptionType}_{signal.SelectedStrike:F0}";
        if (_reEntryCooldowns.TryGetValue(dirStrikeKey, out var dirCooldownExpiry) &&
            DateTime.UtcNow < dirCooldownExpiry)
        {
            var remaining = (dirCooldownExpiry - DateTime.UtcNow).TotalMinutes;
            RecordSkipOrVeto($"[{signalProfile.Symbol}] Strike cooldown ({remaining:F1}m left): {signal.SelectedStrike:F0} {signal.SelectedOptionType}");
            _logger.LogWarning("[AUTO-TRADER RE-ENTRY COOLDOWN VETO] Rejected {Direction} for Strike {Strike}: Cooldown active for another {Mins:F1} minutes following recent exit.",
                signal.Direction, signal.SelectedStrike, remaining);
            return;
        }

        // Index Direction Cooldown: Enforce 5-minute lockout on same index direction (e.g. NIFTY_CE) to prevent strike-hopping
        var indexDirKey = $"{signalProfile.UnderlyingKey}_{signal.SelectedOptionType}";
        if (_reEntryCooldowns.TryGetValue(indexDirKey, out var indexCooldownExpiry) &&
            DateTime.UtcNow < indexCooldownExpiry)
        {
            var remaining = (indexCooldownExpiry - DateTime.UtcNow).TotalMinutes;
            RecordSkipOrVeto($"[{signalProfile.Symbol}] Index direction cooldown ({remaining:F1}m left): {signal.SelectedOptionType}");
            _logger.LogWarning("[AUTO-TRADER RE-ENTRY COOLDOWN VETO] Rejected {Direction} for {Underlying}: 5-minute post-exit cooling period active for another {Mins:F1} minutes to prevent strike-hopping.",
                signal.Direction, signal.UnderlyingKey, remaining);
            return;
        }

        var activeExpStr = _subscriptionManager.GetCurrentExpiry(signal.UnderlyingKey);
        if (!string.IsNullOrWhiteSpace(activeExpStr) &&
            DateTime.TryParse(activeExpStr, out var activeExp) &&
            signal.SelectedExpiry.Date != activeExp.Date)
        {
            RecordSkipOrVeto($"[{signalProfile.Symbol}] Expiry mismatch: signal={signal.SelectedExpiry:dd-MMM-yyyy} vs active={activeExp:dd-MMM-yyyy}");
            _logger.LogWarning("[AUTO-TRADER EXPIRY VETO] Rejected order for {Symbol}: Expiry {Exp:dd-MMM-yyyy} does not match current active weekly expiry {ActiveExp:dd-MMM-yyyy} for {Underlying}. Non-current expiries are strictly disabled.",
                signal.SelectedInstrumentKey, signal.SelectedExpiry, activeExp, signal.UnderlyingKey);
            return;
        }

        // Sequential execution lock: prevent concurrent tick executions or race conditions between exits and entries
        await _orderExecutionLock.WaitAsync();
        try
        {
            // Check open positions to manage concurrent trades and reverse signals
            var openPositions = await _paperEngine.GetOpenPositionsAsync();

            // Reverse position handling: If we hold CE and get a strong PE signal (or vice versa), close opposite position
            foreach (var pos in openPositions)
            {
                bool isOpposite = (isBuyCe && pos.OptionType == OptionType.PE) ||
                                  (isBuyPe && pos.OptionType == OptionType.CE);
                if (isOpposite)
                {
                    var holdDuration = DateTime.UtcNow - pos.OpenedAtUtc;
                    if (holdDuration < TimeSpan.FromMinutes(3))
                    {
                        _logger.LogInformation("[AUTO-TRADER ANTI-WHIPSAW] Signal reversal detected ({PosType} -> {SignalDir}), but position was opened only {Seconds:F0}s ago (< 180s). Holding position to protect against churn.",
                            pos.OptionType, signal.Direction, holdDuration.TotalSeconds);
                        return;
                    }

                    _logger.LogInformation("[AUTO-TRADER] Signal reversal detected after {Mins:F1} mins. Closing opposite position {Symbol} before entering {Direction}...",
                        holdDuration.TotalMinutes, pos.TradingSymbol, signal.Direction);

                    var closeResult = await _paperEngine.ClosePositionAsync(pos.Id, "SignalReversalExit", pos.CurrentLtp);
                    if (closeResult.IsSuccess)
                    {
                        // Synchronously mirror exit to MegaBull so the old position is confirmed closed before opening a new one
                        try
                        {
                            var mbExitId = await _megaBullService.ClosePositionAsync(
                                pos.TradingSymbol ?? string.Empty,
                                pos.OptionType.ToString(),
                                pos.StrikePrice,
                                pos.ExpiryDate,
                                pos.Quantity);
                            _logger.LogInformation("[MEGABULL] Reversal exit order mirrored to MegaBull: OrderId={OrderId} for {Symbol}",
                                mbExitId, pos.TradingSymbol);
                        }
                        catch (Exception ex)
                        {
                            _logger.LogError(ex, "[MEGABULL] Failed to mirror reversal exit to MegaBull for {Symbol}", pos.TradingSymbol);
                        }
                    }
                }
            }

            // Check if already holding the exact contract
            if (openPositions.Any(p => p.InstrumentKey == signal.SelectedInstrumentKey && p.IsOpen))
            {
                _logger.LogInformation("[AUTO-TRADER] Already holding active position for {Key}. Avoiding duplicate entry.",
                    signal.SelectedInstrumentKey);
                return;
            }

            // Pre-trade risk validation
            var riskValidation = await _riskService.ValidatePreTradeAsync(signal);
            if (!riskValidation.IsApproved)
            {
                var reasonsText = string.Join("; ", riskValidation.VetoReasons);
                RecordSkipOrVeto($"[{signalProfile.Symbol}] Risk veto: {reasonsText}");
                _logger.LogWarning("[AUTO-TRADER RISK VETO] Order rejected: {Reasons}", reasonsText);
                return;
            }

            // Oversized Single-Lot & Remaining Daily Budget Risk Guard
            // Protects against Bank Nifty monthly 1-lot risk (> daily loss limit) AND prevents opening a ₹2,200 risk trade when only ₹800 daily loss room remains
            var dailyStatus = await _riskService.GetDailyRiskStatusAsync();
            decimal minSingleLotRisk = Math.Round(signalProfile.LotSize * Math.Max(2m, signal.EntryPremium * 0.12m), 2);
            if (dailyStatus.DailyLossLimit > 0m &&
                (minSingleLotRisk > dailyStatus.DailyLossLimit ||
                 (dailyStatus.DailyLossRemaining > 0m && minSingleLotRisk > dailyStatus.DailyLossRemaining)))
            {
                var riskMsg = minSingleLotRisk > dailyStatus.DailyLossLimit
                    ? $"[{signalProfile.Symbol}] Oversized 1-lot risk veto: Min 12% SL risk ₹{minSingleLotRisk:F0} exceeds daily loss limit ₹{dailyStatus.DailyLossLimit:F0}"
                    : $"[{signalProfile.Symbol}] Remaining daily loss budget veto: Min 12% SL risk ₹{minSingleLotRisk:F0} exceeds remaining daily loss room ₹{dailyStatus.DailyLossRemaining:F0}";
                RecordSkipOrVeto(riskMsg);
                _logger.LogWarning("[AUTO-TRADER RISK VETO] {Reason}", riskMsg);
                return;
            }

            // Live Option Quote Re-Anchor & Stale Snapshot Drift Guard (never buy at a 60s-old snapshot price if market has already moved)
            try
            {
                var liveOptionQuote = await _upstoxClient.GetMarketQuoteAsync(signal.SelectedInstrumentKey);
                if (liveOptionQuote != null && liveOptionQuote.LastPrice > 0m && signal.EntryPremium > 0m)
                {
                    decimal liveLtp = liveOptionQuote.LastPrice;
                    decimal driftPct = Math.Round(((liveLtp - signal.EntryPremium) / signal.EntryPremium) * 100m, 2);

                    if (liveLtp <= signal.StopLossPremium || driftPct <= -4.0m || driftPct >= 10.0m)
                    {
                        var driftMsg = $"[{signalProfile.Symbol}] Stale snapshot drift veto for {signal.SelectedInstrumentKey}: Snapshot ₹{signal.EntryPremium:F2} vs Live ₹{liveLtp:F2} ({driftPct:+0.0;-0.0}%)";
                        RecordSkipOrVeto(driftMsg);
                        _logger.LogWarning("[AUTO-TRADER DRIFT VETO] {Reason}", driftMsg);
                        return;
                    }

                    // Re-anchor entry, SL (12%-15%), and targets (1:2 / 1:3) to real-time live LTP
                    decimal riskRatio = Math.Clamp((signal.EntryPremium - signal.StopLossPremium) / signal.EntryPremium, 0.12m, 0.15m);
                    decimal liveRisk = Math.Max(2m, Math.Round(liveLtp * riskRatio, 2));
                    signal.EntryPremium = liveLtp;
                    signal.StopLossPremium = Math.Max(0.50m, Math.Round(liveLtp - liveRisk, 2));
                    signal.Target1Premium = Math.Round(liveLtp + (liveRisk * 2.0m), 2);
                    signal.Target2Premium = Math.Round(liveLtp + (liveRisk * 3.0m), 2);
                    signal.RiskAmount = Math.Round(liveRisk * signalProfile.LotSize, 2);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Live option quote check failed for {Key}; proceeding with snapshot LTP.", signal.SelectedInstrumentKey);
            }

            // Punch the order automatically
            _logger.LogInformation("[AUTO-TRADER PUNCHING ORDER] Initiating BUY for {Symbol} | Direction: {Dir} | Confidence: {Conf}% | Entry: ₹{Entry} | SL: ₹{SL} | Target: ₹{Tgt}",
                signal.SelectedInstrumentKey, signal.Direction, signal.Confidence, signal.EntryPremium, signal.StopLossPremium, signal.Target1Premium);

            var execResult = await _paperEngine.ExecuteSignalAsync(signal, simulateSlippage: true);
            if (execResult.IsSuccess)
            {
                _totalOrdersPunchedToday++;
                _lastExecutionTime = DateTime.UtcNow;
                _logger.LogInformation("[AUTO-TRADER ORDER FILLED] Successfully punched BUY {Symbol} (Qty: {Qty}) @ ₹{Price:F2} | Order ID: {OrderId} | SL: ₹{SL:F2} | Tgt: ₹{Tgt:F2}",
                    execResult.TradingSymbol, execResult.Quantity, execResult.ExecutedPrice, execResult.OrderId, execResult.StopLossPrice, execResult.TargetPrice);

                // Synchronously mirror BUY order to MegaBull external paper trading platform
                try
                {
                    var mbOrderId = await _megaBullService.PlaceOrderAsync(
                        execResult.TradingSymbol,
                        signal.SelectedOptionType.ToString(),
                        signal.SelectedStrike,
                        signal.SelectedExpiry,
                        execResult.Quantity,
                        "BUY");

                    _logger.LogInformation("[MEGABULL] Synced BUY order #{OrderId} for {Symbol} (Qty: {Qty})",
                        mbOrderId, execResult.TradingSymbol, execResult.Quantity);
                }
                catch (Exception ex)
                {
                    _logger.LogError(ex, "[MEGABULL] Failed to mirror BUY order to MegaBull for {Symbol}", execResult.TradingSymbol);
                }
            }
            else
            {
                RecordSkipOrVeto($"[{signalProfile.Symbol}] Execution failed: {execResult.Message}");
                _logger.LogWarning("[AUTO-TRADER ORDER FAILED] Could not fill order: {Message}", execResult.Message);
            }
        }
        catch (Exception ex)
        {
            RecordSkipOrVeto($"[{signalProfile.Symbol}] Exception: {ex.GetType().Name}: {ex.Message}");
            _logger.LogError(ex, "Error auto-punching order for signal {SignalId}", signal.Id);
        }
        finally
        {
            _orderExecutionLock.Release();
        }
    }

    private async Task MonitorOpenPositionsAsync(CancellationToken ct)
    {
        var openPositions = await _paperEngine.GetOpenPositionsAsync(ct);
        if (openPositions.Count == 0) return;

        foreach (var pos in openPositions)
        {
            decimal ltp = 0m;

            // 1. Direct quote lookup
            try
            {
                var quote = await _upstoxClient.GetMarketQuoteAsync(pos.InstrumentKey, ct);
                if (quote != null && quote.LastPrice > 0m)
                {
                    ltp = quote.LastPrice;
                }
            }
            catch
            {
                // Fallback below
            }

            // 2. Snapshot quote fallback by strike and option type (Index aware)
            if (ltp <= 0m && pos.StrikePrice > 0m)
            {
                try
                {
                    var underlyingKey = pos.TradingSymbol?.StartsWith("BANKNIFTY", StringComparison.OrdinalIgnoreCase) == true
                        ? IndexRegistry.BankNiftyKey
                        : pos.TradingSymbol?.StartsWith("SENSEX", StringComparison.OrdinalIgnoreCase) == true
                            ? IndexRegistry.SensexKey
                            : IndexRegistry.Nifty50Key;

                    var snapshot = await _snapshotEngine.GetLatestSnapshotAsync(underlyingKey, ct);
                    if (snapshot?.Quotes != null)
                    {
                        var matched = snapshot.Quotes.FirstOrDefault(q =>
                            q.StrikePrice == pos.StrikePrice &&
                            q.OptionType == pos.OptionType);

                        if (matched != null && matched.Ltp > 0m)
                        {
                            ltp = matched.Ltp;
                        }
                    }
                }
                catch
                {
                    // Fallback below
                }
            }

            if (ltp <= 0m)
            {
                ltp = pos.CurrentLtp;
            }

            if (ltp > 0m)
            {
                await _paperEngine.UpdatePositionPricesAsync(pos.InstrumentKey, ltp, ct);
            }
        }
    }

    private async Task TriggerAutonomousEvaluationAsync(CancellationToken ct)
    {
        foreach (var profile in IndexRegistry.SupportedIndices.Where(p => p.IsEnabled))
        {
            try
            {
                var context = await BuildStrategyAnalysisContextAsync(profile.UnderlyingKey, ct);
                if (context != null)
                {
                    await _strategyEngine.EvaluateStrategiesAsync(context, ct);
                }
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Autonomous evaluation tick check failed for {Key}", profile.UnderlyingKey);
            }
        }
    }

    private async Task<StrategyAnalysisContext?> BuildStrategyAnalysisContextAsync(string underlyingKey, CancellationToken ct)
    {
        var candles1m = await GetEffectiveCandlesAsync(underlyingKey, CandleTimeframe.OneMinute, 3, ct);
        var candles5m = await GetEffectiveCandlesAsync(underlyingKey, CandleTimeframe.FiveMinute, 3, ct);
        var candles15m = await GetEffectiveCandlesAsync(underlyingKey, CandleTimeframe.FifteenMinute, 5, ct);

        if (candles1m.Count == 0 && candles5m.Count == 0)
        {
            return null;
        }

        var currentExpiry = _subscriptionManager.GetCurrentExpiry(underlyingKey);
        var snapshot = (!string.IsNullOrWhiteSpace(currentExpiry)
            ? await _snapshotEngine.GetLatestSnapshotAsync(underlyingKey, currentExpiry, ct)
            : null) ?? await _snapshotEngine.GetLatestSnapshotAsync(underlyingKey, ct);
        var optionsReport = snapshot != null
            ? _optionsIntelligence.AnalyzeSnapshot(snapshot)
            : new OptionsIntelligenceReportDto();

        DateTime todayUtc = DateTime.UtcNow.Date;
        var todayCandles = candles1m.Where(c => c.CandleTimeUtc.Date == todayUtc).ToList();

        // Prefer live 1m WebSocket candle close over 60-second-old option snapshot spot price
        decimal liveCandleSpot = todayCandles.Count > 0 && todayCandles[^1].Close > 0m ? todayCandles[^1].Close : 0m;
        decimal currentSpot = liveCandleSpot > 0m
            ? liveCandleSpot
            : (snapshot?.UnderlyingPrice > 0m
                ? snapshot.UnderlyingPrice
                : (candles1m.Count > 0 ? candles1m[^1].Close : 25500m));

        decimal intradayHigh = todayCandles.Count > 0 ? todayCandles.Max(c => c.High) : currentSpot;
        decimal intradayLow = todayCandles.Count > 0 ? todayCandles.Min(c => c.Low) : currentSpot;

        // Calculate Previous Day High, Low & Close for CPR and Breakout evaluation
        var prevDayCandles = candles15m.Where(c => c.CandleTimeUtc.Date < todayUtc).ToList();
        var lastPrevDate = prevDayCandles.Count > 0 ? prevDayCandles.Max(c => c.CandleTimeUtc.Date) : DateTime.MinValue;
        var lastDayCandles = prevDayCandles.Where(c => c.CandleTimeUtc.Date == lastPrevDate).ToList();
        decimal prevDayHigh = lastDayCandles.Count > 0 ? lastDayCandles.Max(c => c.High) : 0m;
        decimal prevDayLow = lastDayCandles.Count > 0 ? lastDayCandles.Min(c => c.Low) : 0m;
        decimal prevDayClose = lastDayCandles.Count > 0 ? lastDayCandles.Last().Close : 0m;

        CprResult? dailyCpr = null;
        if (lastDayCandles.Count > 0 && prevDayHigh > 0m && prevDayLow > 0m)
        {
            dailyCpr = _indicatorService.CalculateDailyCpr(prevDayHigh, prevDayLow, prevDayClose);
        }

        var mtfState = _indicatorService.CalculateMultiTimeframeState(
            underlyingKey, candles1m, candles5m, candles15m, dailyCpr);

        decimal? indiaVix = null;
        try
        {
            var vixQuote = await _upstoxClient.GetMarketQuoteAsync("NSE_INDEX|India VIX", ct);
            if (vixQuote != null && vixQuote.LastPrice > 0m)
            {
                indiaVix = vixQuote.LastPrice;
            }
        }
        catch
        {
            // Fallback
        }

        return new StrategyAnalysisContext
        {
            UnderlyingKey = underlyingKey,
            CurrentPrice = currentSpot,
            IndiaVix = indiaVix,
            MultiTimeframeState = mtfState,
            OptionsReport = optionsReport,
            IntradayHigh = intradayHigh,
            IntradayLow = intradayLow,
            PreviousDayHigh = prevDayHigh,
            PreviousDayLow = prevDayLow,
            PreviousDayClose = prevDayClose,
            EvaluationTimeUtc = DateTime.UtcNow
        };
    }

    private async Task<IReadOnlyList<MarketCandle>> GetEffectiveCandlesAsync(
        string instrumentKey,
        CandleTimeframe timeframe,
        int days,
        CancellationToken ct)
    {
        var liveCandles = _candleEngine.GetRecentCandles(instrumentKey, timeframe, 150);
        if (liveCandles.Count >= 75)
        {
            return liveCandles;
        }

        var (unit, interval) = timeframe switch
        {
            CandleTimeframe.OneMinute => ("minutes", 1),
            CandleTimeframe.FiveMinute => ("minutes", 5),
            CandleTimeframe.FifteenMinute => ("minutes", 15),
            _ => ("minutes", 1)
        };

        var now = DateTime.Now;
        var toDate = now.ToString("yyyy-MM-dd");
        var fromDate = now.AddDays(-days).ToString("yyyy-MM-dd");

        var allCandles = new Dictionary<DateTime, MarketCandle>();

        // 1. Completed historical candles from previous trading sessions
        try
        {
            var historical = await _upstoxClient.GetHistoricalCandlesAsync(
                instrumentKey, unit, interval, toDate, fromDate, ct);
            foreach (var c in historical)
            {
                allCandles[c.Timestamp] = new MarketCandle
                {
                    InstrumentKey = instrumentKey,
                    Timeframe = timeframe,
                    CandleTimeUtc = c.Timestamp,
                    Open = c.Open,
                    High = c.High,
                    Low = c.Low,
                    Close = c.Close,
                    Volume = c.Volume,
                    OpenInterest = c.OpenInterest,
                    IsFinalized = true,
                    CreatedAtUtc = DateTime.UtcNow
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch historical candles for {Key}", instrumentKey);
        }

        // 2. Today's live intraday candles from Upstox Intraday Candle API
        try
        {
            var intraday = await _upstoxClient.GetIntradayCandlesAsync(
                instrumentKey, unit, interval, ct);
            foreach (var c in intraday)
            {
                allCandles[c.Timestamp] = new MarketCandle
                {
                    InstrumentKey = instrumentKey,
                    Timeframe = timeframe,
                    CandleTimeUtc = c.Timestamp,
                    Open = c.Open,
                    High = c.High,
                    Low = c.Low,
                    Close = c.Close,
                    Volume = c.Volume,
                    OpenInterest = c.OpenInterest,
                    IsFinalized = true,
                    CreatedAtUtc = DateTime.UtcNow
                };
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Failed to fetch intraday candles for {Key}", instrumentKey);
        }

        // 3. Overlay any live WebSocket candles
        foreach (var c in liveCandles)
        {
            allCandles[c.CandleTimeUtc] = c;
        }

        return allCandles.Values.OrderBy(c => c.CandleTimeUtc).ToList();
    }

    private async Task HandlePositionClosedAsync(PaperTrade trade)
    {
        _totalOrdersExitedToday++;

        // Enforce 15-minute re-entry cooldown on the closed contract and strike
        var profile = IndexRegistry.GetProfile(trade.TradingSymbol ?? trade.InstrumentKey);
        var cooldownUntil = DateTime.UtcNow.AddMinutes(15);
        if (!string.IsNullOrWhiteSpace(trade.InstrumentKey))
        {
            _reEntryCooldowns[trade.InstrumentKey] = cooldownUntil;
        }
        var dirStrikeKey = $"{profile.UnderlyingKey}_{trade.OptionType}_{trade.StrikePrice:F0}";
        _reEntryCooldowns[dirStrikeKey] = cooldownUntil;

        // Enforce 5-minute directional cooldown across the ENTIRE underlying index (e.g. NIFTY_CE)
        // Prevents "strike-hopping" (exiting 25900 CE on a pullback and immediately buying 25950 CE during the same pullback)
        var indexDirKey = $"{profile.UnderlyingKey}_{trade.OptionType}";
        _reEntryCooldowns[indexDirKey] = DateTime.UtcNow.AddMinutes(5);

        _logger.LogInformation("[AUTO-TRADER COOLDOWN ENFORCED] 15-minute re-entry lockout applied for {Symbol} ({Direction} Strike {Strike:F0}) until {Time:HH:mm:ss} UTC.",
            trade.TradingSymbol, trade.OptionType, trade.StrikePrice, cooldownUntil);

        _logger.LogInformation("[AUTO-TRADER POSITION CLOSED] {Symbol} ({Qty} shares) exited @ ₹{Exit:F2} (Entry: ₹{Entry:F2}) | Gross: ₹{Gross:F2} | Charges: ₹{Charges:F2} | Net PnL: ₹{Net:F2} ({Return:F1}%) | Exit Reason: {Reason} | Duration: {Mins} mins",
            trade.TradingSymbol, trade.Quantity, trade.ExitPrice, trade.EntryPrice, trade.GrossPnL, trade.TotalCharges, trade.NetPnL, trade.ReturnPercent, trade.ExitReason, trade.DurationMinutes);

        // If this exit was already mirrored synchronously during SignalReversalExit, avoid duplicate sell order to MegaBull
        if (trade.ExitReason == "SignalReversalExit")
        {
            return;
        }

        // Mirror exit order to MegaBull synchronously
        try
        {
            var mbExitId = await _megaBullService.ClosePositionAsync(
                trade.TradingSymbol ?? string.Empty,
                trade.OptionType.ToString(),
                trade.StrikePrice,
                trade.ExpiryDate,
                trade.Quantity);

            _logger.LogInformation("[MEGABULL] Synced EXIT/SELL order #{OrderId} for {Symbol}",
                mbExitId, trade.TradingSymbol);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "[MEGABULL] Failed to mirror exit order to MegaBull for {Symbol}", trade.TradingSymbol);
        }
    }

    private async Task CheckIntradaySquareOffAsync(DateTime istNow, CancellationToken ct)
    {
        var squareOffTime = new TimeSpan(15, 15, 0);
        var marketCloseTime = new TimeSpan(15, 30, 0);

        if (istNow.TimeOfDay >= squareOffTime && istNow.TimeOfDay < marketCloseTime)
        {
            if (_lastSquareOffDate.Date != istNow.Date)
            {
                _lastSquareOffDate = istNow.Date;
                _logger.LogInformation("[AUTONOMOUS INTRADAY AUTO SQUARE-OFF] 15:15 IST reached. Closing all open positions...");
                await AutoSquareOffAllAsync("IntradaySquareOff1515", ct);
            }
        }
    }

    public async Task<int> AutoSquareOffAllAsync(string reason = "AutonomousSquareOff", CancellationToken ct = default)
    {
        var results = await _paperEngine.SquareOffAllPositionsAsync(reason, ct);
        _logger.LogInformation("[AUTO-TRADER] Squared off {Count} positions ({Reason})", results.Count, reason);
        return results.Count;
    }

    public Task SetEnabledAsync(bool enabled, CancellationToken ct = default)
    {
        IsEnabled = enabled;
        _logger.LogInformation("Autonomous auto-trading status changed: IsEnabled={Enabled}", enabled);
        return Task.CompletedTask;
    }

    public AutonomousTradingStatusDto GetStatus()
    {
        return new AutonomousTradingStatusDto
        {
            IsEnabled = IsEnabled,
            ExecutionMode = ExecutionMode,
            MinConfidenceThreshold = MinConfidenceThreshold,
            IsMarketHoursOnly = IsMarketHoursOnly,
            LastExecutionTime = _lastExecutionTime,
            TotalOrdersPunchedToday = _totalOrdersPunchedToday,
            TotalOrdersExitedToday = _totalOrdersExitedToday,
            ActivePositionsCount = _paperEngine.GetOpenPositionsAsync().GetAwaiter().GetResult().Count,
            StatusMessage = IsEnabled ? "Autonomous Trader Active (Simulated Paper Execution)" : "Autonomous Trader Paused",
            LastSkipOrVetoReason = _lastSkipOrVetoReason,
            LastSkipOrVetoTimeUtc = _lastSkipOrVetoTimeUtc
        };
    }

    private void RecordSkipOrVeto(string reason)
    {
        _lastSkipOrVetoReason = reason;
        _lastSkipOrVetoTimeUtc = DateTime.UtcNow;
    }

    public async Task<OrderExecutionResult> ForceTriggerSignalAndExecuteAsync(ForceSignalExecutionRequest request, CancellationToken ct = default)
    {
        bool isCe = string.Equals(request.OptionType, "CE", StringComparison.OrdinalIgnoreCase);
        decimal strike = request.StrikePrice ?? 25500m;
        decimal premium = request.Premium ?? 125.50m;
        decimal sl = Math.Max(1.0m, Math.Round(premium - 25m, 2));
        decimal t1 = Math.Round(premium + 50m, 2);
        decimal t2 = Math.Round(premium + 80m, 2);
        string instrumentKey = $"NSE_FO|NIFTY{strike:0}{(isCe ? "CE" : "PE")}";
        string tradingSymbol = $"NIFTY {strike:0} {(isCe ? "CE" : "PE")}";

        DateTime selectedExpiry = !string.IsNullOrWhiteSpace(_subscriptionManager.CurrentExpiry) && DateTime.TryParse(_subscriptionManager.CurrentExpiry, out var parsedExp)
            ? parsedExp.Date
            : new DateTime(2026, 11, 23);

        var signal = new StrategySignal
        {
            Id = Guid.NewGuid(),
            SignalTimeUtc = DateTime.UtcNow,
            UnderlyingKey = "NSE_INDEX|Nifty 50",
            UnderlyingPrice = 25500m,
            Direction = isCe ? SignalDirection.BuyCe : SignalDirection.BuyPe,
            StrategyFamily = StrategyFamily.TrendFollowing,
            MarketRegime = MarketRegimeType.StrongBullish,
            BullishScore = isCe ? request.Confidence : 20m,
            BearishScore = !isCe ? request.Confidence : 20m,
            Confidence = request.Confidence,
            SelectedInstrumentKey = instrumentKey,
            SelectedStrike = strike,
            SelectedOptionType = isCe ? OptionType.CE : OptionType.PE,
            SelectedExpiry = selectedExpiry,
            EntryPremium = premium,
            StopLossPremium = sl,
            Target1Premium = t1,
            Target2Premium = t2,
            RecommendedQuantity = 65,
            LotSize = 65,
            RiskAmount = (premium - sl) * 65,
            RewardToRiskRatio = 2.0m,
            ConfigurationVersion = "1.0",
            IsExecuted = false,
            Reasons = new List<SignalReason>
            {
                new() { Category = "Manual/Test", ScoreContribution = request.Confidence, Description = "Manual simulated trigger for end-to-end testing." }
            }
        };

        _logger.LogInformation("[AUTO-TRADER FORCE EXECUTE] Manually triggered {Symbol} order punch...", tradingSymbol);
        var result = await _paperEngine.ExecuteSignalAsync(signal, simulateSlippage: true, ct);
        if (result.IsSuccess)
        {
            _totalOrdersPunchedToday++;
            _lastExecutionTime = DateTime.UtcNow;

            try
            {
                var megaBullOrderId = await _megaBullService.PlaceOrderAsync(
                    result.TradingSymbol,
                    isCe ? "CE" : "PE",
                    strike,
                    signal.SelectedExpiry,
                    result.Quantity,
                    "BUY",
                    ct);

                if (!string.IsNullOrEmpty(megaBullOrderId))
                {
                    result.Message += $" | MegaBull Order #{megaBullOrderId} Placed Successfully";
                }
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "[MEGABULL] Failed to mirror test BUY order to MegaBull");
            }
        }

        return result;
    }

    private bool IsTradingHours()
    {
        var istNow = TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, _istZone);
        if (istNow.DayOfWeek == DayOfWeek.Saturday || istNow.DayOfWeek == DayOfWeek.Sunday) return false;
        var start = new TimeSpan(9, 30, 0);
        var end = new TimeSpan(15, 10, 0);
        return istNow.TimeOfDay >= start && istNow.TimeOfDay <= end;
    }

    private static TimeZoneInfo ResolveIstTimeZone()
    {
        try { return TimeZoneInfo.FindSystemTimeZoneById("India Standard Time"); }
        catch
        {
            try { return TimeZoneInfo.FindSystemTimeZoneById("Asia/Kolkata"); }
            catch { return TimeZoneInfo.CreateCustomTimeZone("IST", TimeSpan.FromHours(5.5), "India Standard Time", "India Standard Time"); }
        }
    }
}
