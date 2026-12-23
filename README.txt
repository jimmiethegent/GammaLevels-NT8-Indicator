GAMMA LEVELS FOR NINJATRADER 8
==============================
Draws estimated S&P 500 option gamma levels (support, resistance, walls, gamma flip)
on an ES or MES chart. Built and used on NinjaTrader 8.1.8.2; please update to a current 8.1.

IMPORTANT: USE AT YOUR OWN RISK
Not financial advice. Trading futures and options can lose you more than you deposit.
The software is provided "as is", with no warranty, and to the fullest extent permitted
by law the author is not liable for any trading loss or other damage from using it.
By using it you accept the full terms in DISCLAIMER.txt.

INSTALL
1. Close NinjaTrader. Unzip this file anywhere.
   (Do not use Tools > Import: this is a plain copy, not a NinjaTrader export file.)
2. Open  Documents\NinjaTrader 8\bin\Custom
3. Copy everything in this zip's Indicators folder into the Indicators folder there.
4. Copy everything in this zip's AddOns folder into the AddOns folder there.
   All 29 .cs files are needed, including the ones with Schwab in the name.
5. Start NinjaTrader, open New > NinjaScript Editor, and press F5 to compile.
   Any error in ANY indicator on your PC stops the compile, so check which file it names.
6. Open an ES or MES chart, right-click > Indicators, and add GammaLevels.

FIRST SETTINGS (1. General)
- Data source: choose Cboe. It needs no account, login or key. The data is Cboe's public
  file, about 15 minutes delayed, and Cboe can change or block it at any time.
- Cboe symbol: _SPX for ES/MES. (_NDX is for NQ/MNQ.)
- Optional, 4. History: "Save the option chain every" = 0 stops it saving 15-25 MB a day.

CONNECTING YOUR OWN API
There is no box to type an API key into. The indicator can read two feeds, Cboe and Schwab;
any other one needs a small code addition. Your NinjaTrader data connection supplies the
chart prices, not the option chain.

The API must supply, for SPX index options, all expirations from 0 to 21 days:
  - strike, expiration, call or put, and the option root (SPX or SPXW)
  - open interest
  - implied volatility
  - the current SPX index price, ideally with its time
Volume, bid, ask, gamma and delta are used too if available.
An API that only has futures or stock prices cannot produce these levels.

For whoever writes the addition:
  - Indicators\GammaLevels.cs: add a value to enum GammaDataSource, a download method like
    GetSchwabPayload, and a branch in GetSourcedPayload and where the parser is chosen
    (search for SchwabChainParser).
  - AddOns\GammaCore.Schwab.cs is the example parser: it turns the reply into a ChainSnapshot.
  - Keep API keys out of the .cs files.

The levels are a model's estimate of dealer positioning, not a signal or trading advice.
