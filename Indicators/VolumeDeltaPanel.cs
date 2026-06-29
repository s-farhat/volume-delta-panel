// ============================================================================
// VolumeDeltaPanel.cs — NinjaTrader 8 Indicator — Version E
//
// Delta-focused bottom panel optimized for fast readability while trading.
//
// Layout:
//   Background: Total Volume histogram (wide bars, neutral gray, semi-transparent,
//               rising from panel bottom — own virtual Y-scale, never affects
//               delta auto-scale)
//   Foreground: Delta Volume histogram (narrower bars, green/red, centered on zero)
//   Optional:   % Delta line (default OFF)
//   Overlay:    Stats box — mode: CurrentBar / LastClosedBar / HoveredBar
//
// The layered histogram design makes participation vs aggressor imbalance
// instantly visible: high volume + weak delta = absorption; strong delta +
// strong volume = conviction.
//
// Trade classification uses the standard aggressor-side approximation
// via OnMarketData (trade data, not Level 2):
//   price >= ask  → BuyVolume   (Tier 1)
//   price <= bid  → SellVolume  (Tier 1)
//   between       → last-known-side fallback (Tier 2)
//   no quotes     → uptick/downtick fallback (Tier 3)
//
// Formulas:
//   DeltaVolume = BuyVolume - SellVolume
//   TotalVolume = BuyVolume + SellVolume
//   %Delta      = (DeltaVolume / TotalVolume) * 100   (0 if TotalVolume == 0)
//
// Historical bars require Tick Replay. Without it, total volume falls
// back to Volume[0] and delta/pctdelta are not drawn (transparent).
//
// HoveredBar mode: per-bar values are stored in Series<double>/Series<bool>.
// Mouse tracking is done via ChartControl.MouseMove event handler (WPF),
// which stores the hovered bar index for OnRender to read.
//
// Stats box uses SharpDX OnRender for hardware-accelerated text.
// Compact formatting: 12840 → "12.8k", 1500000 → "1.5M".
//
// Version E changes:
//   - Removed all Print() calls from hot paths (C1 fix)
//   - Fixed CheckNewBar() first-bar snapshot bug (C2 fix)
//   - Added BarsRequiredToPlot guard
//   - Robust mouse event subscription (unsub-before-sub pattern)
//   - Improved exception handling in mouse handler
//
// Version F changes:
//   - Bar-boundary fix: trades are now BUFFERED in OnMarketData and applied in
//     OnBarUpdate (authoritative CurrentBar). Removes reliance on CurrentBar being
//     advanced inside OnMarketData, so the first trade of a new bar can no longer leak
//     into the prior bar's delta. (Predicated on NT8 firing OnMarketData before
//     OnBarUpdate — verify with Tick Replay; see PR notes.)
//   - Thread-safety: per-bar Series reads from OnRender now go through SafeSeriesValue/
//     SafeSeriesBool (try/catch) — NT8 Series aren't thread-safe across the calc/render
//     threads, which could throw at the right edge under fast tape.
//   - Robustness: re-subscribe mouse events in OnRender if ChartControl wasn't ready at
//     State.DataLoaded (HoveredBar mode could otherwise be silently dead).
// ============================================================================

#region Using declarations
using System;
using System.ComponentModel;
using System.ComponentModel.DataAnnotations;
using System.Windows.Media;
using System.Xml.Serialization;
using NinjaTrader.Cbi;
using NinjaTrader.Data;
using NinjaTrader.Gui;
using NinjaTrader.Gui.Chart;
using NinjaTrader.Gui.Tools;
using NinjaTrader.NinjaScript;
using SharpDX;
using SharpDX.DirectWrite;
#endregion

// SharpDX.Direct2D1 is NOT imported to avoid Brush ambiguity with
// System.Windows.Media.Brush. All Direct2D types use full qualification.

namespace NinjaTrader.NinjaScript.Indicators
{
	public class VolumeDeltaPanel : Indicator
	{
		#region Private Fields

		// ── Debug flag — flip to true for diagnostics, never ship as true ──
		private const bool DebugLogging = false;

		// ── Stats box position constants ──
		// Used by StatsBoxPosition property (int, 0–3)
		private const int PosTopRight    = 0;
		private const int PosTopLeft     = 1;
		private const int PosBottomRight = 2;
		private const int PosBottomLeft  = 3;

		// ── Stats box mode constants ──
		// Used by StatsMode property (int, 0–2)
		// Int constants instead of enum — NT8 NinjaScript compiler
		// chokes on sibling types in the same file as an indicator.
		private const int ModeCurrentBar    = 0;
		private const int ModeLastClosedBar = 1;
		private const int ModeHoveredBar    = 2;

		// ── Per-bar series (indexed by BarsAgo, written every OnBarUpdate) ──
		private Series<double> seriesBuyVol;
		private Series<double> seriesSellVol;
		private Series<double> seriesTotal;
		private Series<double> seriesDelta;
		private Series<double> seriesPctDelta;
		private Series<bool>   seriesHasTick;

		// ── Per-bar accumulators (reset by CheckNewBar on bar transition) ──
		private double barBuyVol;
		private double barSellVol;

		// Bar transition guard — idempotent: once set, no double-reset.
		private int processedBar;

		// Quote tracking for aggressor-side classification
		private double currentBid;
		private double currentAsk;

		// Fallback state for trades between bid/ask or when quotes unavailable
		private double lastTradePrice;
		private bool   lastSideWasBuy;

		// True once OnMarketData Last has fired for the current bar
		private bool hasTickData;

		// ── Deferred-tick buffer (bar-boundary fix) ──
		// Trades are CLASSIFIED in OnMarketData (which needs live bid/ask) but APPLIED in
		// OnBarUpdate, where CurrentBar is authoritative. This removes the dependency on
		// CurrentBar being already advanced inside OnMarketData — so a trade that opens a new
		// bar can no longer leak into the prior bar's delta if OnMarketData fires before the
		// bar series advances. (Calculate.OnEachTick guarantees an OnBarUpdate per trade tick,
		// so a buffered tick is always flushed on the very next update.)
		private double pendingBuyVol;
		private double pendingSellVol;
		private bool   pendingHasTick;

		// ── Last-closed-bar snapshot (captured at bar transition) ──
		private double closedBuyVol;
		private double closedSellVol;
		private double closedTotal;
		private double closedDelta;
		private double closedPctDelta;
		private bool   closedHasData;

		// ── Stats box display values (written by OnBarUpdate, read by OnRender) ──
		// Both callbacks are dispatched on the UI thread — no race possible.
		private double statsBuyVol;
		private double statsSellVol;
		private double statsDelta;
		private double statsTotal;
		private double statsPctDelta;
		private bool   statsHasData;
		private bool   statsReady;

		// ── Plot index constants ──
		private const int PlotDelta    = 0;  // primary histogram
		private const int PlotTotalVol = 1;  // secondary line
		private const int PlotPctDelta = 2;  // optional line

		// ── Hovered bar index (written by MouseMove handler, read by OnRender) ──
		// Both run on the UI thread — no synchronization needed.
		private int hoveredBarIdx = -1;

		// ── Mouse event subscription guard ──
		private bool mouseEventsSubscribed;

		// ── SharpDX resources for stats box + custom total volume bars ──
		private SharpDX.Direct2D1.SolidColorBrush dxStatsBgBrush;
		private SharpDX.Direct2D1.SolidColorBrush dxStatsTextBrush;
		private SharpDX.Direct2D1.SolidColorBrush dxStatsPosBrush;
		private SharpDX.Direct2D1.SolidColorBrush dxStatsNegBrush;
		private SharpDX.Direct2D1.SolidColorBrush dxTotalVolBrush;
		private TextFormat dxStatsFormat;

		private static readonly System.Windows.Media.Color FallbackPosColor =
			System.Windows.Media.Color.FromRgb(46, 139, 87);    // SeaGreen
		private static readonly System.Windows.Media.Color FallbackNegColor =
			System.Windows.Media.Color.FromRgb(220, 20, 60);    // Crimson

		// Stats box layout constants
		private const float StatsBoxW  = 160f;
		private const float StatsLineH = 15f;
		private const float StatsLines = 6f;
		private const float StatsPadX  = 6f;
		private const float StatsPadY  = 4f;
		private const float StatsMargin = 6f;

		// Total volume bar layout constants
		private const float TotalVolWidthMultiplier = 1.4f;
		private const float TotalVolMinHalfWidth    = 3f;
		private const float TotalVolUsableRatio     = 0.92f;  // 8% top margin

		#endregion

		#region Lifecycle

		protected override void OnStateChange()
		{
			if (State == State.SetDefaults)
			{
				Description = "Delta-focused bottom panel with stats box.";
				Name        = "VolumeDeltaPanel";
				Calculate   = Calculate.OnEachTick;
				IsOverlay   = false;
				IsSuspendedWhileInactive = true;
				DrawOnPricePanel         = false;
				BarsRequiredToPlot       = 1;

				// ── Colors ──
				PositiveDeltaBrush = Brushes.SeaGreen;
				NegativeDeltaBrush = Brushes.Crimson;
				TotalVolumeBrush   = Brushes.DimGray;
				PercentDeltaBrush  = Brushes.Gold;

				// ── Visibility ──
				ShowTotalVolume      = false;
				ShowPercentDeltaLine = false;
				ShowStatsBox         = true;
				CompactNumberFormatting = true;
				StatsBoxOpacity      = 80;
				StatsBoxPosition     = PosTopRight;
				StatsMode            = ModeCurrentBar;

				// ── Plots ──
				// [0] Delta Volume — primary histogram, thick bars
				AddPlot(new Stroke(Brushes.SeaGreen, 5), PlotStyle.Bar, "DeltaVolume");
				// [1] Total Volume — placeholder (rendered custom as background bars)
				AddPlot(new Stroke(Brushes.DimGray, 1), PlotStyle.Line, "TotalVolume");
				// [2] % Delta — optional line (default off)
				AddPlot(new Stroke(Brushes.Gold, 2), PlotStyle.Line, "PercentDelta");

				// Zero reference line
				AddLine(Brushes.DimGray, 0, "ZeroLine");
			}
			else if (State == State.DataLoaded)
			{
				processedBar   = -1;
				barBuyVol      = 0;
				barSellVol     = 0;
				currentBid     = 0;
				currentAsk     = 0;
				lastTradePrice = 0;
				lastSideWasBuy = true;
				hasTickData    = false;
				pendingBuyVol  = 0;
				pendingSellVol = 0;
				pendingHasTick = false;
				statsReady     = false;

				seriesBuyVol   = new Series<double>(this);
				seriesSellVol  = new Series<double>(this);
				seriesTotal    = new Series<double>(this);
				seriesDelta    = new Series<double>(this);
				seriesPctDelta = new Series<double>(this);
				seriesHasTick  = new Series<bool>(this);

				hoveredBarIdx = -1;
				SubscribeMouseEvents();
			}
			else if (State == State.Terminated)
			{
				UnsubscribeMouseEvents();
				DisposeSharpDXResources();
			}
		}

		/// <summary>
		/// Subscribes to ChartControl mouse events using unsub-before-sub
		/// pattern to guarantee exactly one subscription.
		/// </summary>
		private void SubscribeMouseEvents()
		{
			if (ChartControl == null) return;

			// Unsub first — safe even if never subscribed (delegate removal
			// is a no-op when the handler isn't in the invocation list).
			ChartControl.MouseMove  -= OnChartMouseMove;
			ChartControl.MouseLeave -= OnChartMouseLeave;
			ChartControl.MouseMove  += OnChartMouseMove;
			ChartControl.MouseLeave += OnChartMouseLeave;
			mouseEventsSubscribed = true;
		}

		/// <summary>
		/// Unsubscribes from ChartControl mouse events. Safe to call
		/// multiple times or when never subscribed.
		/// </summary>
		private void UnsubscribeMouseEvents()
		{
			if (ChartControl != null && mouseEventsSubscribed)
			{
				ChartControl.MouseMove  -= OnChartMouseMove;
				ChartControl.MouseLeave -= OnChartMouseLeave;
				mouseEventsSubscribed = false;
			}
		}

		#endregion

		#region OnMarketData — Trade Classification

		protected override void OnMarketData(MarketDataEventArgs e)
		{
			if (e.MarketDataType == MarketDataType.Bid)
			{
				currentBid = e.Price;
				return;
			}
			if (e.MarketDataType == MarketDataType.Ask)
			{
				currentAsk = e.Price;
				return;
			}
			if (e.MarketDataType != MarketDataType.Last)
				return;

			// Classify the trade now (needs live bid/ask), but BUFFER it into pending* —
			// it is applied to the bar in OnBarUpdate, where CurrentBar is authoritative.
			// We deliberately do NOT touch the bar accumulators or CurrentBar here, so a
			// stale CurrentBar at a bar boundary can never misattribute this tick.
			double price = e.Price;
			long   vol   = e.Volume;

			// Three-tier aggressor classification:
			// Tier 1: price vs bid/ask (most accurate)
			// Tier 2: last-known-side (price between bid and ask)
			// Tier 3: uptick/downtick (no quotes available)

			if (currentAsk > 0 && price >= currentAsk)
			{
				pendingBuyVol += vol;
				lastSideWasBuy = true;
			}
			else if (currentBid > 0 && price <= currentBid)
			{
				pendingSellVol += vol;
				lastSideWasBuy = false;
			}
			else if (currentBid > 0 && currentAsk > 0)
			{
				if (lastSideWasBuy)
					pendingBuyVol += vol;
				else
					pendingSellVol += vol;
			}
			else
			{
				if (lastTradePrice > 0 && price > lastTradePrice)
				{
					pendingBuyVol += vol;
					lastSideWasBuy = true;
				}
				else if (lastTradePrice > 0 && price < lastTradePrice)
				{
					pendingSellVol += vol;
					lastSideWasBuy = false;
				}
				else
				{
					if (lastSideWasBuy)
						pendingBuyVol += vol;
					else
						pendingSellVol += vol;
				}
			}

			pendingHasTick = true;
			lastTradePrice = price;
		}

		#endregion

		#region OnBarUpdate — Plot Values

		protected override void OnBarUpdate()
		{
			CheckNewBar();

			// Apply ticks buffered in OnMarketData since the last update — now that any bar
			// transition has been resolved against an authoritative CurrentBar (in CheckNewBar
			// above), the buffered trades land in the correct bar.
			if (pendingHasTick)
			{
				barBuyVol  += pendingBuyVol;
				barSellVol += pendingSellVol;
				hasTickData = true;
				pendingBuyVol  = 0;
				pendingSellVol = 0;
				pendingHasTick = false;
			}

			double total;
			double delta;
			double pctDelta;
			double buyVol;
			double sellVol;
			bool   hasTick = hasTickData;

			if (hasTick)
			{
				buyVol  = barBuyVol;
				sellVol = barSellVol;
				total   = buyVol + sellVol;
				delta   = buyVol - sellVol;
				pctDelta = total > 0 ? (delta / total) * 100.0 : 0;
			}
			else
			{
				// Historical without Tick Replay — volume only, delta unknown
				total    = Volume[0];
				delta    = 0;
				pctDelta = 0;
				buyVol   = 0;
				sellVol  = 0;
			}

			// ── Plot 0: Delta Volume (primary histogram) ──
			Values[PlotDelta][0] = delta;
			if (!hasTick)
				PlotBrushes[PlotDelta][0] = Brushes.Transparent;
			else
				PlotBrushes[PlotDelta][0] = delta >= 0
					? PositiveDeltaBrush
					: NegativeDeltaBrush;

			// ── Plot 1: Total Volume — excluded from auto-scale ──
			// Raw total volume is drawn custom in OnRender with its own
			// virtual Y-scale. Setting 0 + Transparent here prevents it
			// from inflating the delta histogram's Y-axis range.
			Values[PlotTotalVol][0] = 0;
			PlotBrushes[PlotTotalVol][0] = Brushes.Transparent;

			// ── Plot 2: % Delta (optional line, default off) ──
			Values[PlotPctDelta][0] = pctDelta;
			if (!ShowPercentDeltaLine || !hasTick)
				PlotBrushes[PlotPctDelta][0] = Brushes.Transparent;
			else
				PlotBrushes[PlotPctDelta][0] = PercentDeltaBrush;

			// ── Persist per-bar values into series for HoveredBar lookup ──
			seriesBuyVol[0]   = buyVol;
			seriesSellVol[0]  = sellVol;
			seriesTotal[0]    = total;
			seriesDelta[0]    = delta;
			seriesPctDelta[0] = pctDelta;
			seriesHasTick[0]  = hasTick;

			// ── Update stats box values for OnRender ──
			// HoveredBar mode resolves in OnRender; here we set the
			// fallback values (used when hover cannot be resolved).
			if (StatsMode == ModeLastClosedBar && CurrentBar > 0)
			{
				statsBuyVol   = closedBuyVol;
				statsSellVol  = closedSellVol;
				statsTotal    = closedTotal;
				statsDelta    = closedDelta;
				statsPctDelta = closedPctDelta;
				statsHasData  = closedHasData;
			}
			else
			{
				statsBuyVol   = buyVol;
				statsSellVol  = sellVol;
				statsTotal    = total;
				statsDelta    = delta;
				statsPctDelta = pctDelta;
				statsHasData  = hasTick;
			}
			statsReady    = true;
		}

		#endregion

		#region SharpDX Resource Management

		private static System.Windows.Media.Color SafeGetColor(
			Brush wpfBrush, System.Windows.Media.Color fallback)
		{
			SolidColorBrush scb = wpfBrush as SolidColorBrush;
			return (scb != null) ? scb.Color : fallback;
		}

		public override void OnRenderTargetChanged()
		{
			DisposeSharpDXResources();

			if (RenderTarget == null) return;

			System.Windows.Media.Color posC = SafeGetColor(PositiveDeltaBrush, FallbackPosColor);
			System.Windows.Media.Color negC = SafeGetColor(NegativeDeltaBrush, FallbackNegColor);

			dxStatsBgBrush = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget,
				new Color4(0.08f, 0.08f, 0.10f, StatsBoxOpacity / 100f));

			dxStatsTextBrush = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget,
				new Color4(0.88f, 0.88f, 0.88f, 0.9f));

			dxStatsPosBrush = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget,
				new Color4(posC.R / 255f, posC.G / 255f, posC.B / 255f, 0.95f));

			dxStatsNegBrush = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget,
				new Color4(negC.R / 255f, negC.G / 255f, negC.B / 255f, 0.95f));

			System.Windows.Media.Color volC = SafeGetColor(TotalVolumeBrush,
				System.Windows.Media.Color.FromRgb(105, 105, 105));
			dxTotalVolBrush = new SharpDX.Direct2D1.SolidColorBrush(RenderTarget,
				new Color4(volC.R / 255f, volC.G / 255f, volC.B / 255f, 0.22f));

			dxStatsFormat = new TextFormat(
				NinjaTrader.Core.Globals.DirectWriteFactory,
				"Consolas", 11f);
			dxStatsFormat.TextAlignment      = TextAlignment.Leading;
			dxStatsFormat.ParagraphAlignment  = ParagraphAlignment.Center;
			dxStatsFormat.WordWrapping        = WordWrapping.NoWrap;
		}

		private void DisposeSharpDXResources()
		{
			if (dxStatsBgBrush   != null) { dxStatsBgBrush.Dispose();   dxStatsBgBrush   = null; }
			if (dxStatsTextBrush != null) { dxStatsTextBrush.Dispose(); dxStatsTextBrush = null; }
			if (dxStatsPosBrush  != null) { dxStatsPosBrush.Dispose();  dxStatsPosBrush  = null; }
			if (dxStatsNegBrush  != null) { dxStatsNegBrush.Dispose();  dxStatsNegBrush  = null; }
			if (dxTotalVolBrush  != null) { dxTotalVolBrush.Dispose();  dxTotalVolBrush  = null; }
			if (dxStatsFormat    != null) { dxStatsFormat.Dispose();    dxStatsFormat    = null; }
		}

		#endregion

		#region OnRender — Total Volume Bars + Stats Box

		protected override void OnRender(ChartControl chartControl, ChartScale chartScale)
		{
			base.OnRender(chartControl, chartScale);

			if (RenderTarget == null || ChartPanel == null) return;

			// Defensive: ChartControl may not have been ready at State.DataLoaded (which would
			// leave HoveredBar mode silently dead). We are guaranteed a live ChartControl here,
			// so wire mouse tracking up now if it never got subscribed.
			if (!mouseEventsSubscribed)
				SubscribeMouseEvents();

			// ── Custom total volume background bars (independent Y-scale) ──
			RenderTotalVolumeBars(chartControl);

			// ── Stats box ──
			if (!ShowStatsBox || !statsReady) return;
			if (dxStatsBgBrush == null || dxStatsTextBrush == null) return;
			if (dxStatsFormat == null) return;

			// ── Resolve display values ──
			double dispBuyVol   = statsBuyVol;
			double dispSellVol  = statsSellVol;
			double dispTotal    = statsTotal;
			double dispDelta    = statsDelta;
			double dispPctDelta = statsPctDelta;
			bool   dispHasData  = statsHasData;

			if (StatsMode == ModeHoveredBar)
			{
				int idx = hoveredBarIdx;
				if (idx >= 0 && idx <= CurrentBar)
				{
					dispBuyVol   = SafeSeriesValue(seriesBuyVol, idx);
					dispSellVol  = SafeSeriesValue(seriesSellVol, idx);
					dispTotal    = SafeSeriesValue(seriesTotal, idx);
					dispDelta    = SafeSeriesValue(seriesDelta, idx);
					dispPctDelta = SafeSeriesValue(seriesPctDelta, idx);
					dispHasData  = SafeSeriesBool(seriesHasTick, idx);
				}
				// else: keep fallback values from OnBarUpdate
			}

			float panelX = ChartPanel.X;
			float panelY = ChartPanel.Y;
			float panelW = ChartPanel.W;
			float panelH = ChartPanel.H;

			float boxH = StatsLines * StatsLineH + StatsPadY * 2;
			float boxX, boxY;

			switch (StatsBoxPosition)
			{
				case PosTopLeft:
					boxX = panelX + StatsMargin;
					boxY = panelY + StatsMargin;
					break;
				case PosBottomRight:
					boxX = panelX + panelW - StatsBoxW - StatsMargin;
					boxY = panelY + panelH - boxH - StatsMargin;
					break;
				case PosBottomLeft:
					boxX = panelX + StatsMargin;
					boxY = panelY + panelH - boxH - StatsMargin;
					break;
				default: // PosTopRight
					boxX = panelX + panelW - StatsBoxW - StatsMargin;
					boxY = panelY + StatsMargin;
					break;
			}

			// Background
			RenderTarget.FillRectangle(
				new RectangleF(boxX, boxY, StatsBoxW, boxH),
				dxStatsBgBrush);

			// Text area
			float textX = boxX + StatsPadX;
			float textW = StatsBoxW - StatsPadX * 2;
			float lineY = boxY + StatsPadY;

			bool compact = CompactNumberFormatting;
			var neutral  = dxStatsTextBrush;
			var deltaBr  = dispDelta >= 0 ? dxStatsPosBrush : dxStatsNegBrush;

			// ── Mode label ──
			string modeLabel =
				StatsMode == ModeLastClosedBar ? "◀ Closed" :
				StatsMode == ModeHoveredBar
					? (hoveredBarIdx >= 0 ? "⊕ Hover" : "⊕ Hover (—)")
					: "▶ Current";
			DrawStatsLine(textX, lineY, textW, modeLabel, neutral);
			lineY += StatsLineH;

			if (dispHasData)
			{
				DrawStatsLine(textX, lineY, textW, "Tot:  " + FormatVolume(dispTotal, compact), neutral);
				lineY += StatsLineH;
				DrawStatsLine(textX, lineY, textW, "Buy:  " + FormatVolume(dispBuyVol, compact), neutral);
				lineY += StatsLineH;
				DrawStatsLine(textX, lineY, textW, "Sell: " + FormatVolume(dispSellVol, compact), neutral);
				lineY += StatsLineH;
				DrawStatsLine(textX, lineY, textW, "Δ:    " + FormatDelta(dispDelta, compact), deltaBr);
				lineY += StatsLineH;
				DrawStatsLine(textX, lineY, textW, "%Δ:   " + FormatPct(dispPctDelta), deltaBr);
			}
			else
			{
				// No tick data — show volume, mark delta as unavailable
				DrawStatsLine(textX, lineY, textW, "Tot:  " + FormatVolume(dispTotal, compact), neutral);
				lineY += StatsLineH;
				DrawStatsLine(textX, lineY, textW, "Buy:  —", neutral);
				lineY += StatsLineH;
				DrawStatsLine(textX, lineY, textW, "Sell: —", neutral);
				lineY += StatsLineH;
				DrawStatsLine(textX, lineY, textW, "Δ:    —", neutral);
				lineY += StatsLineH;
				DrawStatsLine(textX, lineY, textW, "%Δ:   —", neutral);
			}
		}

		private void DrawStatsLine(float x, float y, float w,
			string text, SharpDX.Direct2D1.SolidColorBrush brush)
		{
			RenderTarget.DrawText(text, dxStatsFormat,
				new RectangleF(x, y, w, StatsLineH), brush);
		}

		/// <summary>
		/// Draws total volume as background histogram bars with their own
		/// virtual Y-scale, independent of the delta histogram's auto-scale.
		/// Bars rise from panel bottom upward. Width is ~2x the delta bars
		/// (derived from bar spacing) so they read as a distinct background
		/// layer behind the narrower delta histogram.
		/// </summary>
		private void RenderTotalVolumeBars(ChartControl chartControl)
		{
			if (!ShowTotalVolume) return;
			if (ChartBars == null || dxTotalVolBrush == null) return;

			int fromIdx = ChartBars.FromIndex;
			int toIdx   = Math.Min(ChartBars.ToIndex, CurrentBar);
			if (fromIdx > toIdx) return;

			// Find max total volume in visible range for scaling.
			// This iterates ~50-200 bars (typical visible range) per frame —
			// the cost is trivial compared to the FillRectangle calls below.
			double maxVol = 0;
			for (int i = fromIdx; i <= toIdx; i++)
			{
				double vol = SafeSeriesValue(seriesTotal, i);
				if (vol > maxVol) maxVol = vol;
			}
			if (maxVol <= 0) return;

			float panelBot = ChartPanel.Y + ChartPanel.H;
			float usableH  = ChartPanel.H * TotalVolUsableRatio;

			// Bar half-width from chart bar spacing.
			// Target: ~2x the delta bar visual width for clear layering.
			float halfW = Math.Max((float)chartControl.BarWidth * TotalVolWidthMultiplier,
				TotalVolMinHalfWidth);

			for (int i = fromIdx; i <= toIdx; i++)
			{
				double vol = SafeSeriesValue(seriesTotal, i);
				if (vol <= 0) continue;

				float barX = chartControl.GetXByBarIndex(ChartBars, i);
				float barH = (float)(vol / maxVol) * usableH;
				float barY = panelBot - barH;

				RenderTarget.FillRectangle(
					new RectangleF(barX - halfW, barY, halfW * 2f, barH),
					dxTotalVolBrush);
			}
		}

		#endregion

		#region Mouse Tracking — HoveredBar

		/// <summary>
		/// Tracks the bar under the mouse cursor for HoveredBar stats mode.
		/// Subscribed to ChartControl.MouseMove in State.DataLoaded.
		/// Runs on the UI thread — same thread as OnRender.
		/// </summary>
		private void OnChartMouseMove(object sender, System.Windows.Input.MouseEventArgs e)
		{
			if (StatsMode != ModeHoveredBar) return;
			if (ChartControl == null || ChartBars == null) return;

			try
			{
				System.Windows.Point pos = e.GetPosition(
					ChartControl as System.Windows.IInputElement);
				int mouseX = (int)pos.X;

				int idx = ChartBars.GetBarIdxByX(ChartControl, mouseX);

				// Clamp to visible and valid range
				if (idx < ChartBars.FromIndex) idx = ChartBars.FromIndex;
				if (idx > ChartBars.ToIndex)   idx = ChartBars.ToIndex;
				if (idx < 0 || idx > CurrentBar)
				{
					if (hoveredBarIdx != -1)
					{
						hoveredBarIdx = -1;
						ChartControl.InvalidateVisual();
					}
					return;
				}

				if (hoveredBarIdx != idx)
				{
					hoveredBarIdx = idx;
					ChartControl.InvalidateVisual();
				}
			}
			catch (Exception ex)
			{
				hoveredBarIdx = -1;
				if (DebugLogging)
					NinjaTrader.Code.Output.Process(
						"VDP: MouseMove exception: " + ex.Message,
						PrintTo.OutputTab1);
			}
		}

		/// <summary>
		/// Resets hovered bar when the mouse leaves the chart.
		/// </summary>
		private void OnChartMouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
		{
			hoveredBarIdx = -1;
			if (ChartControl != null)
				ChartControl.InvalidateVisual();
		}

		#endregion

		#region Helpers

		/// <summary>
		/// Snapshots the just-closed bar and resets per-bar accumulators when CurrentBar
		/// advances. Called only from OnBarUpdate, where CurrentBar is authoritative — trade
		/// ticks are buffered in OnMarketData (pending*) and applied in OnBarUpdate AFTER this
		/// runs, so the first trade of a new bar can never be misattributed to the prior bar
		/// regardless of the OnMarketData/OnBarUpdate callback order.
		/// Idempotent: once processedBar equals CurrentBar, subsequent calls are no-ops.
		///
		///   - Historical (no Tick Replay): OnMarketData never fires, hasTickData stays false
		///     → closedHasData = false, correctly signalling "no delta data" for the bar.
		/// </summary>
		private void CheckNewBar()
		{
			if (CurrentBar != processedBar)
			{
				// Only snapshot previous bar if one exists.
				// On the very first bar (processedBar == -1), there is no
				// meaningful prior state to capture — accumulators are zero
				// and hasTickData is false from initialization.
				if (processedBar >= 0)
				{
					double prevTotal = barBuyVol + barSellVol;
					closedBuyVol    = barBuyVol;
					closedSellVol   = barSellVol;
					closedTotal     = prevTotal;
					closedDelta     = barBuyVol - barSellVol;
					closedPctDelta  = prevTotal > 0
						? ((barBuyVol - barSellVol) / prevTotal) * 100.0 : 0;
					closedHasData   = hasTickData;
				}

				barBuyVol   = 0;
				barSellVol  = 0;
				hasTickData = false;
				processedBar = CurrentBar;
			}
		}

		/// <summary>
		/// Cross-thread-safe read of a per-bar Series from OnRender (render thread) while
		/// OnBarUpdate (calc thread) may be writing it. NT8 Series are not thread-safe, so a
		/// fast right-edge tick can otherwise throw "value at index not valid" mid-render.
		/// </summary>
		private static double SafeSeriesValue(Series<double> series, int barIndex)
		{
			try { if (series != null && barIndex >= 0) return series.GetValueAt(barIndex); }
			catch { /* transient cross-thread read — fall through to fallback */ }
			return 0;
		}

		private static bool SafeSeriesBool(Series<bool> series, int barIndex)
		{
			try { if (series != null && barIndex >= 0) return series.GetValueAt(barIndex); }
			catch { /* transient cross-thread read — fall through to fallback */ }
			return false;
		}

		/// <summary>
		/// Formats a volume value. Compact: 12840 → "12.8k", 1500000 → "1.5M".
		/// Non-compact: locale thousands separator via N0.
		/// </summary>
		private static string FormatVolume(double value, bool compact)
		{
			if (!compact)
				return ((long)value).ToString("N0");

			double abs = Math.Abs(value);
			if (abs >= 1000000)
				return (value / 1000000).ToString("0.#") + "M";
			if (abs >= 1000)
				return (value / 1000).ToString("0.#") + "k";
			return ((long)value).ToString();
		}

		/// <summary>
		/// Formats a delta value with explicit sign. Compact: +3040 → "+3k".
		/// </summary>
		private static string FormatDelta(double value, bool compact)
		{
			string sign = value >= 0 ? "+" : "";
			if (!compact)
				return sign + ((long)value).ToString("N0");

			double abs = Math.Abs(value);
			if (abs >= 1000000)
				return sign + (value / 1000000).ToString("0.#") + "M";
			if (abs >= 1000)
				return sign + (value / 1000).ToString("0.#") + "k";
			return sign + ((long)value).ToString();
		}

		/// <summary>
		/// Formats a percent delta with explicit sign: +24.3%.
		/// </summary>
		private static string FormatPct(double value)
		{
			string sign = value >= 0 ? "+" : "";
			return sign + value.ToString("0.#") + "%";
		}

		#endregion

		#region Properties

		// ── Colors ───────────────────────────────────────────────────

		[XmlIgnore]
		[Display(Name = "Positive Delta Color", GroupName = "1. Colors", Order = 1,
			Description = "Color for positive delta bars and stats text")]
		public Brush PositiveDeltaBrush { get; set; }
		[Browsable(false)]
		public string PositiveDeltaBrushSerialize
		{
			get { return Serialize.BrushToString(PositiveDeltaBrush); }
			set { PositiveDeltaBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Negative Delta Color", GroupName = "1. Colors", Order = 2,
			Description = "Color for negative delta bars and stats text")]
		public Brush NegativeDeltaBrush { get; set; }
		[Browsable(false)]
		public string NegativeDeltaBrushSerialize
		{
			get { return Serialize.BrushToString(NegativeDeltaBrush); }
			set { NegativeDeltaBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "Total Volume Color", GroupName = "1. Colors", Order = 3,
			Description = "Color for total volume background bars")]
		public Brush TotalVolumeBrush { get; set; }
		[Browsable(false)]
		public string TotalVolumeBrushSerialize
		{
			get { return Serialize.BrushToString(TotalVolumeBrush); }
			set { TotalVolumeBrush = Serialize.StringToBrush(value); }
		}

		[XmlIgnore]
		[Display(Name = "% Delta Color", GroupName = "1. Colors", Order = 4,
			Description = "Color for the optional percent delta line")]
		public Brush PercentDeltaBrush { get; set; }
		[Browsable(false)]
		public string PercentDeltaBrushSerialize
		{
			get { return Serialize.BrushToString(PercentDeltaBrush); }
			set { PercentDeltaBrush = Serialize.StringToBrush(value); }
		}

		// ── Visibility ──────────────────────────────────────────────

		[NinjaScriptProperty]
		[Display(Name = "Show Total Volume Bars", GroupName = "2. Visibility", Order = 1,
			Description = "Show total volume as semi-transparent background bars behind delta")]
		public bool ShowTotalVolume { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Show % Delta Line", GroupName = "2. Visibility", Order = 2,
			Description = "Show percent delta as a line plot (default off — see stats box)")]
		public bool ShowPercentDeltaLine { get; set; }

		// ── Stats Box ───────────────────────────────────────────────

		[NinjaScriptProperty]
		[Display(Name = "Show Stats Box", GroupName = "3. Stats Box", Order = 1,
			Description = "Show the stats overlay with current bar breakdown")]
		public bool ShowStatsBox { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Compact Numbers", GroupName = "3. Stats Box", Order = 2,
			Description = "Format numbers as 12.8k / 1.5M instead of 12,840 / 1,500,000")]
		public bool CompactNumberFormatting { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Stats Box Opacity (%)", GroupName = "3. Stats Box", Order = 3,
			Description = "Background opacity for the stats box")]
		[Range(0, 100)]
		public int StatsBoxOpacity { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Stats Box Position", GroupName = "3. Stats Box", Order = 4,
			Description = "0 = TopRight, 1 = TopLeft, 2 = BottomRight, 3 = BottomLeft")]
		[Range(0, 3)]
		public int StatsBoxPosition { get; set; }

		[NinjaScriptProperty]
		[Display(Name = "Stats Mode", GroupName = "3. Stats Box", Order = 5,
			Description = "0 = CurrentBar (live), 1 = LastClosedBar (prior bar), 2 = HoveredBar (bar under crosshair — works best with crosshair enabled)")]
		[Range(0, 2)]
		public int StatsMode { get; set; }

		// Note: Tick Replay is a chart-level setting, not an indicator property.
		// Enable it in: right-click chart → Data Series → Tick Replay = true.
		// Without Tick Replay, historical bars show total volume only (no delta).

		#endregion
	}
}
