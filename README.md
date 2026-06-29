# Volume Delta Panel — NinjaTrader 8

A clean, fast bottom-panel that makes **order-flow absorption obvious at a glance**: aggressor
**delta** (market-buy − market-sell volume) drawn over **total volume**, so participation and
aggressor imbalance read as one picture.

> High volume + weak delta = **absorption** · Strong delta + strong volume = **conviction**

<!-- TODO: add a screenshot/GIF here, e.g. ![screenshot](docs/screenshot.png) -->

## What it shows

- **Delta histogram** (green/red, centered on zero) — net aggressor volume per bar.
- **Total volume** background bars on their own scale — participation, never distorting the delta auto-scale.
- **% Delta** — optional normalized aggression.
- **Stats box** — per-bar Total / Buy / Sell / Δ / %Δ, in three modes: **Current**, **Last Closed**, or **Hovered** bar.

## How to read it

| You see | It means |
|---|---|
| Big total volume, small/opposite delta | **Absorption** — aggressors getting eaten by passive limits |
| Strong delta + strong volume | **Conviction** — real, one-sided flow |
| Price into resistance, buy-delta fading | Buyers exhausting → rejection risk |
| New low, sell-delta drying up | Sellers exhausting → bounce risk |

It's **context/confirmation**, not a signal generator. Trade it *with* price and levels, not on its own.

## Requirements

- **NinjaTrader 8**
- **Level 1 data** (last trade + best bid/ask) — no Level 2 / DOM subscription needed.
- **Tick Replay** for delta on *historical* bars. Enable it: right-click chart → **Data Series → Tick Replay = true**.
  Without Tick Replay, past bars show total volume only (delta isn't drawn). Live works out of the box.

Delta uses the standard **aggressor approximation** (trade prints classified vs the best bid/ask) — it is
*not* exchange-provided buy/sell delta, and the between-the-quotes / no-quote cases fall back to
last-known-side and uptick/downtick.

## Install

**Option A — NinjaScript import (recommended):**
1. Download `VolumeDeltaPanel.zip` from the [Releases](../../releases) page.
2. NinjaTrader → **Control Center → Tools → Import → NinjaScript Add-On…** → select the `.zip`.

**Option B — manual:**
1. Copy `Indicators/VolumeDeltaPanel.cs` into
   `Documents\NinjaTrader 8\bin\Custom\Indicators\`.
2. Open the **NinjaScript Editor** and compile (F5).

Then add **VolumeDeltaPanel** to a chart from the Indicators list.

## Settings

- **Colors** — positive/negative delta, total volume, % delta.
- **Show Total Volume Bars** / **Show % Delta Line** (both default off).
- **Stats Box** — show/hide, opacity, position (TopRight/TopLeft/BottomRight/BottomLeft), and mode
  (Current / Last Closed / Hovered).
- **Compact Numbers** — `12.8k` / `1.5M` formatting.

## Disclaimer

Provided **as-is**, for educational/informational purposes only. **Not financial advice.** Trading
futures involves substantial risk. Use at your own risk; verify behavior on your own data before
relying on it.

## License

[MIT](LICENSE) © 2026 Skander Farhat
