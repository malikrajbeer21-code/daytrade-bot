using System;
using System.Collections.Generic;
using System.Globalization;
using cAlgo.API;
using cAlgo.API.Indicators;
using cAlgo.API.Internals;

namespace cAlgo.Robots
{
    // Day Trade Skill Agent - Famous Strategies Edition
    // 7 agents: EMA Trend, RSI+MACD Momentum, Wilder ADX Strength,
    // Turtle Structure Breakout, VWAP, Wyckoff Volume, Psychology Trap.
    // Entry only on 5/7 votes + margin + FOMO chase block.
    // TP1 40% close + breakeven, TP2 30% close + SL lock at TP1, TP3 rest.
    [Robot(TimeZone = TimeZones.UTC, AccessRights = AccessRights.None)]
    public class DayTradeFamousAgents : Robot
    {
        [Parameter("Risk USD Per Trade", DefaultValue = 30.0, MinValue = 1.0, Step = 1.0)]
        public double RiskUsd { get; set; }

        [Parameter("Max Volume (Lots)", DefaultValue = 0.10, MinValue = 0.01, Step = 0.01)]
        public double MaxVolumeLots { get; set; }

        [Parameter("Minimum Agent Votes (out of 7)", DefaultValue = 5, MinValue = 3, MaxValue = 7)]
        public int MinVotes { get; set; }

        [Parameter("SL ATR Multiplier", DefaultValue = 1.5, MinValue = 0.5, Step = 0.1)]
        public double SlAtrMultiplier { get; set; }

        [Parameter("TP1 R Multiple", DefaultValue = 1.0, MinValue = 0.5, Step = 0.5)]
        public double Tp1R { get; set; }

        [Parameter("TP2 R Multiple", DefaultValue = 2.0, MinValue = 1.0, Step = 0.5)]
        public double Tp2R { get; set; }

        [Parameter("TP3 R Multiple", DefaultValue = 3.5, MinValue = 1.5, Step = 0.5)]
        public double Tp3R { get; set; }

        [Parameter("Cooldown Bars", DefaultValue = 4, MinValue = 0)]
        public int CooldownBars { get; set; }

        [Parameter("Max Trades Per Day", DefaultValue = 3, MinValue = 1)]
        public int MaxTradesPerDay { get; set; }

        [Parameter("Max Daily Loss USD (0 = OFF)", DefaultValue = 60.0, MinValue = 0.0, Step = 5.0)]
        public double MaxDailyLossUsd { get; set; }

        [Parameter("Max Spread / ATR Ratio", DefaultValue = 0.20, MinValue = 0.01, Step = 0.01)]
        public double MaxSpreadAtrRatio { get; set; }

        private const string Label = "DayTradeFamousAgents";

        private ExponentialMovingAverage _emaFast;
        private ExponentialMovingAverage _emaSlow;
        private RelativeStrengthIndex _rsi;
        private MacdCrossOver _macd;
        private DirectionalMovementSystem _dms;
        private AverageTrueRange _atr;

        private int _barsSinceTrade = 1000;
        private int _tradesToday;
        private DateTime _currentDay;
        private double _dayStartBalance;

        private class TradeState
        {
            public double SlDist;
            public double InitialVolume;
            public bool Tp1Done;
            public bool Tp2Done;
        }

        private readonly Dictionary<long, TradeState> _states = new Dictionary<long, TradeState>();

        protected override void OnStart()
        {
            _emaFast = Indicators.ExponentialMovingAverage(Bars.ClosePrices, 20);
            _emaSlow = Indicators.ExponentialMovingAverage(Bars.ClosePrices, 50);
            _rsi = Indicators.RelativeStrengthIndex(Bars.ClosePrices, 14);
            _macd = Indicators.MacdCrossOver(26, 12, 9);
            _dms = Indicators.DirectionalMovementSystem(14);
            _atr = Indicators.AverageTrueRange(14, MovingAverageType.Exponential);

            _currentDay = Server.Time.Date;
            _dayStartBalance = Account.Balance;
            _tradesToday = 0;

            Print("DayTrade Famous Agents started | Symbol={0} | TimeFrame={1} | Risk=${2} | MinVotes={3}/7",
                SymbolName, TimeFrame, RiskUsd, MinVotes);
        }

        protected override void OnTick()
        {
            ManageOpenPositions();
        }

        protected override void OnBar()
        {
            _barsSinceTrade++;
            ResetDayIfNeeded();

            if (Bars.Count < 80)
                return;

            if (Positions.FindAll(Label, SymbolName).Length > 0)
                return;

            if (_barsSinceTrade <= CooldownBars)
                return;

            if (_tradesToday >= MaxTradesPerDay)
                return;

            if (MaxDailyLossUsd > 0 && Account.Balance <= _dayStartBalance - MaxDailyLossUsd)
            {
                Print("Daily loss limit hit. No new trade today.");
                return;
            }

            // Last(1) = last completed candle. No repainting.
            double close = Bars.ClosePrices.Last(1);
            double open = Bars.OpenPrices.Last(1);
            double high = Bars.HighPrices.Last(1);
            double low = Bars.LowPrices.Last(1);

            double emaFast = _emaFast.Result.Last(1);
            double emaSlow = _emaSlow.Result.Last(1);
            double rsi = _rsi.Result.Last(1);
            double macdHist = _macd.Histogram.Last(1);
            double adx = _dms.ADX.Last(1);
            double diPlus = _dms.DIPlus.Last(1);
            double diMinus = _dms.DIMinus.Last(1);
            double atr = _atr.Result.Last(1);

            if (double.IsNaN(emaFast) || double.IsNaN(emaSlow) || double.IsNaN(rsi) ||
                double.IsNaN(macdHist) || double.IsNaN(adx) || double.IsNaN(atr) || atr <= 0)
                return;

            double spread = Symbol.Ask - Symbol.Bid;
            if (spread > atr * MaxSpreadAtrRatio)
            {
                Print("Spread too high: {0} | ATR: {1} | Trade skipped", spread, atr);
                return;
            }

            double prevHigh = double.MinValue;
            double prevLow = double.MaxValue;
            for (int i = 2; i <= 21; i++)
            {
                prevHigh = Math.Max(prevHigh, Bars.HighPrices.Last(i));
                prevLow = Math.Min(prevLow, Bars.LowPrices.Last(i));
            }

            double vwap = CalculateSessionVwap();
            double volSma = 0;
            for (int i = 1; i <= 20; i++)
                volSma += Bars.TickVolumes.Last(i);
            volSma /= 20.0;
            double volume = Bars.TickVolumes.Last(1);
            bool volClimax = volSma > 0 && volume > volSma * 1.8;

            // Psychology: panic, euphoria, traps, FOMO chase.
            double candleRange = Math.Max(high - low, Symbol.TickSize);
            double bodyRatio = Math.Abs(close - open) / candleRange;
            double upperWickRatio = (high - Math.Max(open, close)) / candleRange;
            double lowerWickRatio = (Math.Min(open, close) - low) / candleRange;
            double extension = (close - emaFast) / atr;

            bool sweepHigh = high > prevHigh && close < prevHigh;
            bool sweepLow = low < prevLow && close > prevLow;
            bool panicSelling = rsi < 30 && lowerWickRatio > 0.40 && (volClimax || sweepLow);
            bool euphoria = rsi > 70 && upperWickRatio > 0.40 && (volClimax || sweepHigh);
            bool fomoLong = extension > 1.8 && rsi > 68 && bodyRatio > 0.60 && close > open;
            bool fomoShort = extension < -1.8 && rsi < 32 && bodyRatio > 0.60 && close < open;
            bool trapHigh = sweepHigh && upperWickRatio > 0.30;
            bool trapLow = sweepLow && lowerWickRatio > 0.30;

            double roundStep = Math.Pow(10, Math.Floor(Math.Log10(Math.Max(close, Symbol.TickSize))) - 1);
            double nearestRound = Math.Round(close / roundStep) * roundStep;
            bool nearRound = Math.Abs(close - nearestRound) < atr * 0.25;
            bool fomoBlockBuy = fomoLong || (nearRound && extension > 1.5);
            bool fomoBlockSell = fomoShort || (nearRound && extension < -1.5);

            // 7 famous-strategy agents.
            bool trendBuy = emaFast > emaSlow && close > emaFast;
            bool trendSell = emaFast < emaSlow && close < emaFast;

            bool momBuy = rsi > 55 && macdHist > 0;
            bool momSell = rsi < 45 && macdHist < 0;

            bool strengthBuy = adx > 18 && diPlus > diMinus;
            bool strengthSell = adx > 18 && diMinus > diPlus;

            bool structBuy = close > prevHigh || (close > emaFast && close > open);
            bool structSell = close < prevLow || (close < emaFast && close < open);

            bool vwapBuy = close > vwap;
            bool vwapSell = close < vwap;

            bool volBuy = volClimax && close > open;
            bool volSell = volClimax && close < open;

            bool psychBuy = panicSelling || trapLow;
            bool psychSell = euphoria || trapHigh;

            int buyVotes = Count(trendBuy, momBuy, strengthBuy, structBuy, vwapBuy, volBuy, psychBuy);
            int sellVotes = Count(trendSell, momSell, strengthSell, structSell, vwapSell, volSell, psychSell);

            if (buyVotes >= 4 || sellVotes >= 4)
            {
                Print("Votes BUY {0}/7 | SELL {1}/7 | RSI {2:F1} | ADX {3:F1} | ATR {4} | Price {5}",
                    buyVotes, sellVotes, rsi, adx, atr, close);
            }

            bool buySignal = buyVotes >= MinVotes && buyVotes >= sellVotes + 2 && !fomoBlockBuy;
            bool sellSignal = sellVotes >= MinVotes && sellVotes >= buyVotes + 2 && !fomoBlockSell;

            if (!buySignal && !sellSignal)
                return;

            TradeType tradeType = buySignal ? TradeType.Buy : TradeType.Sell;
            int votes = buySignal ? buyVotes : sellVotes;
            double slDist = atr * SlAtrMultiplier;
            double slPips = slDist / Symbol.PipSize;
            double tp3Pips = slDist * Tp3R / Symbol.PipSize;

            double volumeInUnits = Symbol.VolumeForFixedRisk(RiskUsd, slPips, RoundingMode.Down);
            double maxVolumeInUnits = Symbol.QuantityToVolumeInUnits(MaxVolumeLots);
            volumeInUnits = Math.Min(volumeInUnits, maxVolumeInUnits);
            volumeInUnits = Symbol.NormalizeVolumeInUnits(volumeInUnits, RoundingMode.Down);

            if (volumeInUnits < Symbol.VolumeInUnitsMin)
            {
                volumeInUnits = Symbol.VolumeInUnitsMin;
                Print("Risk volume below minimum. Minimum volume used, actual risk can be higher than ${0}.", RiskUsd);
            }

            string comment = string.Format(CultureInfo.InvariantCulture,
                "DT1;{0:R};{1:R}", slDist, volumeInUnits);

            TradeResult result = ExecuteMarketOrder(tradeType, SymbolName, volumeInUnits,
                Label, slPips, tp3Pips, comment);

            if (!result.IsSuccessful || result.Position == null)
            {
                Print("Order failed: {0}", result.Error);
                return;
            }

            _states[result.Position.Id] = new TradeState
            {
                SlDist = slDist,
                InitialVolume = volumeInUnits,
                Tp1Done = false,
                Tp2Done = false
            };

            _barsSinceTrade = 0;
            _tradesToday++;

            double entry = result.Position.EntryPrice;
            double direction = tradeType == TradeType.Buy ? 1 : -1;
            Print("{0} {1} | Votes {2}/7 | Entry {3} | SL {4} | TP1 {5} | TP2 {6} | TP3 {7} | VolumeUnits {8}",
                tradeType, SymbolName, votes, entry,
                entry - direction * slDist,
                entry + direction * slDist * Tp1R,
                entry + direction * slDist * Tp2R,
                entry + direction * slDist * Tp3R,
                volumeInUnits);
        }

        private void ManageOpenPositions()
        {
            Position[] positions = Positions.FindAll(Label, SymbolName);
            var openIds = new HashSet<long>();

            foreach (Position position in positions)
            {
                openIds.Add(position.Id);
                TradeState state = GetOrCreateState(position);
                if (state == null || state.SlDist <= 0)
                    continue;

                double direction = position.TradeType == TradeType.Buy ? 1 : -1;
                double entry = position.EntryPrice;
                double tp1 = entry + direction * state.SlDist * Tp1R;
                double tp2 = entry + direction * state.SlDist * Tp2R;
                double tp3 = entry + direction * state.SlDist * Tp3R;
                double marketPrice = position.TradeType == TradeType.Buy ? Symbol.Bid : Symbol.Ask;

                bool reachedTp1 = direction > 0 ? marketPrice >= tp1 : marketPrice <= tp1;
                bool reachedTp2 = direction > 0 ? marketPrice >= tp2 : marketPrice <= tp2;
                bool reachedTp3 = direction > 0 ? marketPrice >= tp3 : marketPrice <= tp3;

                if (reachedTp3)
                {
                    Print("TP3 reached. Closing remaining position {0}.", position.Id);
                    ClosePosition(position);
                    continue;
                }

                if (reachedTp2 && !state.Tp2Done)
                {
                    state.Tp2Done = true;
                    state.Tp1Done = true;
                    bool closed = TryPartialClose(position, state.InitialVolume * 0.30);
                    ModifyStopLoss(position, tp1);
                    Print("TP2 reached | Partial 30% closed: {0} | SL locked at TP1 {1}", closed, tp1);
                    continue;
                }

                if (reachedTp1 && !state.Tp1Done)
                {
                    state.Tp1Done = true;
                    bool closed = TryPartialClose(position, state.InitialVolume * 0.40);
                    double breakeven = entry + direction * Symbol.TickSize * 2;
                    ModifyStopLoss(position, breakeven);
                    Print("TP1 reached | Partial 40% closed: {0} | SL moved to breakeven {1}", closed, breakeven);
                }
            }

            var removeIds = new List<long>();
            foreach (long id in _states.Keys)
            {
                if (!openIds.Contains(id))
                    removeIds.Add(id);
            }
            foreach (long id in removeIds)
                _states.Remove(id);
        }

        private TradeState GetOrCreateState(Position position)
        {
            TradeState state;
            if (_states.TryGetValue(position.Id, out state))
                return state;

            double slDist = 0;
            double initialVolume = position.VolumeInUnits;

            try
            {
                if (!string.IsNullOrEmpty(position.Comment))
                {
                    string[] parts = position.Comment.Split(';');
                    if (parts.Length == 3 && parts[0] == "DT1")
                    {
                        slDist = double.Parse(parts[1], CultureInfo.InvariantCulture);
                        initialVolume = double.Parse(parts[2], CultureInfo.InvariantCulture);
                    }
                }
            }
            catch
            {
                slDist = 0;
            }

            if (slDist <= 0 && position.StopLoss.HasValue)
                slDist = Math.Abs(position.EntryPrice - position.StopLoss.Value);

            if (slDist <= 0)
                return null;

            state = new TradeState
            {
                SlDist = slDist,
                InitialVolume = initialVolume,
                Tp1Done = position.VolumeInUnits <= initialVolume * 0.65,
                Tp2Done = position.VolumeInUnits <= initialVolume * 0.35
            };
            _states[position.Id] = state;
            return state;
        }

        private bool TryPartialClose(Position position, double requestedVolume)
        {
            double closeVolume = Symbol.NormalizeVolumeInUnits(requestedVolume, RoundingMode.Down);
            if (closeVolume < Symbol.VolumeInUnitsMin)
                return false;
            if (position.VolumeInUnits - closeVolume < Symbol.VolumeInUnitsMin)
                return false;

            TradeResult result = ClosePosition(position, closeVolume);
            if (!result.IsSuccessful)
                Print("Partial close failed: {0}", result.Error);
            return result.IsSuccessful;
        }

        private void ModifyStopLoss(Position position, double newStopLoss)
        {
            if (position.StopLoss.HasValue)
            {
                if (position.TradeType == TradeType.Buy && newStopLoss <= position.StopLoss.Value)
                    return;
                if (position.TradeType == TradeType.Sell && newStopLoss >= position.StopLoss.Value)
                    return;
            }

            TradeResult result = ModifyPosition(position, newStopLoss, position.TakeProfit);
            if (!result.IsSuccessful)
                Print("SL modify failed: {0}", result.Error);
        }

        private double CalculateSessionVwap()
        {
            DateTime barDate = Bars.OpenTimes.Last(1).Date;
            double priceVolume = 0;
            double totalVolume = 0;
            int maxBars = Math.Min(300, Bars.Count - 1);

            for (int i = 1; i <= maxBars; i++)
            {
                if (Bars.OpenTimes.Last(i).Date != barDate)
                    break;

                double typical = (Bars.HighPrices.Last(i) + Bars.LowPrices.Last(i) + Bars.ClosePrices.Last(i)) / 3.0;
                double tickVolume = Bars.TickVolumes.Last(i);
                if (tickVolume <= 0)
                    tickVolume = 1;

                priceVolume += typical * tickVolume;
                totalVolume += tickVolume;
            }

            return totalVolume > 0 ? priceVolume / totalVolume : Bars.ClosePrices.Last(1);
        }

        private void ResetDayIfNeeded()
        {
            if (Server.Time.Date == _currentDay)
                return;

            _currentDay = Server.Time.Date;
            _dayStartBalance = Account.Balance;
            _tradesToday = 0;
            Print("New day. Trades counter reset. Day start balance: {0}", _dayStartBalance);
        }

        private static int Count(params bool[] values)
        {
            int count = 0;
            foreach (bool value in values)
            {
                if (value)
                    count++;
            }
            return count;
        }
    }
}
